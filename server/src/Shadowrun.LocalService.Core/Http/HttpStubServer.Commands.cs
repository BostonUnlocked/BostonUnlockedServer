using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Commands;
using Shadowrun.LocalService.Core.Persistence;

namespace Shadowrun.LocalService.Core.Http
{
    public sealed partial class HttpStubServer
    {
        private const string CommandApiPrefix = "/CommandSystem/Api/v1/";
        private const int MaxUnauthFailuresPerMinute = 20;
        private const int MaxAdminForbiddenPerMinute = 20;
        private const int MaxRateLimitBuckets = 4096;

        private readonly object _commandAuthRateLimitLock = new object();
        private readonly Dictionary<string, List<DateTime>> _commandUnauthFailuresByPeer = new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, List<DateTime>> _commandAdminForbiddenByAccount = new Dictionary<Guid, List<DateTime>>();

        private HttpResponse TryServeCommandSystem(HttpRequest request, string remoteEndpoint)
        {
            if (request == null)
            {
                return null;
            }

            var path = request.Path ?? "/";
            var normalizedPath = NormalizePathForRoute(path);
            if (!StartsWith(normalizedPath, CommandApiPrefix))
            {
                return null;
            }

            if (_commandService == null)
            {
                return NoStoreJsonResponse(503, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "CommandServiceUnavailable" },
                    { "message", "Command service is unavailable." },
                });
            }

            var peerKey = ResolveCommandRateLimitPeerKey(request, remoteEndpoint);
            var relative = normalizedPath.Substring(CommandApiPrefix.Length);
            var method = request.Method ?? "GET";

            // Authenticate first so unauthenticated traffic from a shared proxy/NAT cannot lock out valid sessions.
            string sessionHash;
            Guid callerAccountId;
            SessionAuthMethod authMethod;
            string authError;
            if (!TryAuthenticateCommandRequest(request, out sessionHash, out callerAccountId, out authMethod, out authError))
            {
                if (IsPeerUnauthRateLimited(peerKey))
                {
                    return NoStoreJsonResponse(429, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "TooManyRequests" },
                        { "message", "Too many authentication failures. Please wait a minute and try again." },
                    });
                }

                RecordPeerUnauthFailure(peerKey);
                LogCommandAuthDenied(remoteEndpoint, normalizedPath, Guid.Empty, SessionAuthMethod.Unknown, authError);
                return NoStoreJsonResponse(401, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "Unauthorized" },
                    { "message", authError ?? "Authentication required." },
                });
            }

            // Allow any valid in-memory session to revoke itself via Logout.
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Auth/Logout", StringComparison.OrdinalIgnoreCase))
            {
                RevokeSingleSession(sessionHash);
                return NoStoreJsonResponse(200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "message", "Session revoked." },
                });
            }

            // All other CommandSystem endpoints (Capabilities, Player/*, Admin/*) strictly require a credential-verified session.
            if (!ServerCommandService.IsCredentialVerifiedSession(authMethod))
            {
                if (IsAccountForbiddenRateLimited(callerAccountId))
                {
                    return NoStoreJsonResponse(429, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "TooManyRequests" },
                        { "message", "Too many authorization failures. Please wait a minute and try again." },
                    });
                }

                RecordAccountForbiddenFailure(callerAccountId);
                const string unverifiedReason = "Command API requires a credential-verified session (Cliffhanger login or WebGateway Steam OpenID).";
                LogCommandAuthDenied(remoteEndpoint, normalizedPath, callerAccountId, authMethod, unverifiedReason);
                return NoStoreJsonResponse(403, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "Forbidden" },
                    { "message", unverifiedReason },
                });
            }

            // Capture Boston Recompiled capability headers if present on this request.
            CaptureClientCapabilityHeaders(request, callerAccountId);

            // Common & Player endpoints (credential-verified session)
            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Capabilities", StringComparison.OrdinalIgnoreCase))
            {
                var caps = _commandService.GetCapabilities(callerAccountId, authMethod);
                caps["ok"] = true;
                return NoStoreJsonResponse(200, caps);
            }

            // Extended new-client routes (Spectate, 4v1 MatchLobbies, Game Master, Custom Levels, Party Capabilities)
            var extendedResponse = TryServeExtendedCommandRoutes(request, method, relative, callerAccountId, authMethod);
            if (extendedResponse != null)
            {
                return extendedResponse;
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/BugReport", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                var message = GetString(body, "message");
                var channel = GetString(body, "channel");
                var contextNote = GetString(body, "contextNote");
                var result = _commandService.SubmitBugReport(callerAccountId, channel, message, contextNote, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/AccountName", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                var displayName = GetString(body, "displayName");
                var result = _commandService.SetAccountDisplayName(callerAccountId, displayName, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/ResetSkills", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, true, out body, out parseError))
                {
                    return parseError;
                }

                int? careerIndex;
                string intError;
                if (!TryReadStrictOptionalInt(body, "careerIndex", out careerIndex, out intError))
                {
                    return BadRequestJson(intError);
                }

                string ignoredDenyReason;
                var bypassCooldown = _commandService.IsHttpAdminAuthorized(callerAccountId, authMethod, out ignoredDenyReason);
                var result = _commandService.ResetOwnSkills(callerAccountId, careerIndex, bypassCooldown, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/DeleteAccount/RequestPin", StringComparison.OrdinalIgnoreCase))
            {
                var issue = _commandService.CreateDeleteAccountPin(callerAccountId);
                return NoStoreJsonResponse(200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "pin", issue.Pin ?? string.Empty },
                    { "expiresUtc", issue.ExpiresUtc.ToString("o", CultureInfo.InvariantCulture) },
                    { "expiryMinutes", ServerCommandService.DeleteAccountPinExpiryMinutes },
                    { "message", "Confirmation PIN issued. Enter this 4-digit PIN within " + ServerCommandService.DeleteAccountPinExpiryMinutes.ToString(CultureInfo.InvariantCulture) + " minutes to permanently delete your account." },
                });
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/DeleteAccount/Confirm", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                var pin = GetString(body, "pin");
                string pinError;
                if (!_commandService.TryConsumeDeleteAccountPin(callerAccountId, pin, out pinError))
                {
                    return NoStoreJsonResponse(400, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "InvalidPin" },
                        { "message", pinError ?? "Invalid confirmation PIN." },
                    });
                }

                var identityHash = callerAccountId.ToString("D");
                string deleteError;
                var deleted = _commandService.ExecuteConfirmedAccountDeletion(callerAccountId, identityHash, string.Empty, "http-ui", out deleteError);
                if (!deleted)
                {
                    return NoStoreJsonResponse(500, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "AccountDeletionFailed" },
                        { "message", !IsNullOrWhiteSpace(deleteError) ? deleteError : "Failed to delete account." },
                    });
                }

                return NoStoreJsonResponse(200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "message", "Account deletion completed. All active sessions have been disconnected." },
                });
            }

            // Admin endpoints — strictly fail-closed credential-verified admin check, rate-limited per account.
            if (StartsWith(relative, "Admin/"))
            {
                string denyReason;
                if (!_commandService.IsHttpAdminAuthorized(callerAccountId, authMethod, out denyReason))
                {
                    if (IsAccountForbiddenRateLimited(callerAccountId))
                    {
                        return NoStoreJsonResponse(429, new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "TooManyRequests" },
                            { "message", "Too many forbidden admin requests. Please wait a minute and try again." },
                        });
                    }

                    RecordAccountForbiddenFailure(callerAccountId);
                    LogCommandAuthDenied(remoteEndpoint, normalizedPath, callerAccountId, authMethod, denyReason);
                    return NoStoreJsonResponse(403, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "Forbidden" },
                        { "message", denyReason ?? "Admin authorization required." },
                    });
                }

                return RouteAdminCommandRequest(method, relative.Substring("Admin/".Length), request, callerAccountId);
            }

            return NoStoreJsonResponse(404, new Dictionary<string, object>
            {
                { "ok", false },
                { "code", "NotFound" },
                { "message", "Unknown CommandSystem route." },
            });
        }

        private HttpResponse RouteAdminCommandRequest(string method, string adminRelative, HttpRequest request, Guid callerAccountId)
        {
            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Overview", StringComparison.OrdinalIgnoreCase))
            {
                var overview = _commandService.GetAdminOverview();
                overview["ok"] = true;
                return NoStoreJsonResponse(200, overview);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Announce", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                var message = GetString(body, "message");
                var result = _commandService.BroadcastAnnouncement(callerAccountId, message, "http-ui");
                return BuildCommandActionResponse(result);
            }

            // Strictly self-only: resolves target exclusively from authenticated callerAccountId.
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Self/SetMission", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                int? careerIndex;
                string intError;
                if (!TryReadStrictOptionalInt(body, "careerIndex", out careerIndex, out intError))
                {
                    return BadRequestJson(intError);
                }

                var missionId = GetString(body, "missionId");
                var stateText = GetString(body, "state");

                var desiredState = StoryMissionstate.ReadyToPlay;
                if (!IsNullOrWhiteSpace(stateText))
                {
                    if (string.Equals(stateText.Trim(), "Available", StringComparison.OrdinalIgnoreCase))
                    {
                        desiredState = StoryMissionstate.Available;
                    }
                    else if (string.Equals(stateText.Trim(), "ReadyToPlay", StringComparison.OrdinalIgnoreCase))
                    {
                        desiredState = StoryMissionstate.ReadyToPlay;
                    }
                    else
                    {
                        return BadRequestJson("State must be 'ReadyToPlay' or 'Available'.");
                    }
                }

                var result = _commandService.SetSelfAvailableMission(callerAccountId, careerIndex, missionId, desiredState, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Players/Search", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, true, out body, out parseError))
                {
                    return parseError;
                }

                var query = GetString(body, "query");
                bool includeOffline;
                string boolError;
                if (!TryReadStrictOptionalBool(body, "includeOffline", true, out includeOffline, out boolError))
                {
                    return BadRequestJson(boolError);
                }

                int? limit;
                int? offset;
                string intError;
                if (!TryReadStrictOptionalInt(body, "limit", out limit, out intError))
                {
                    return BadRequestJson(intError);
                }
                if (!TryReadStrictOptionalInt(body, "offset", out offset, out intError))
                {
                    return BadRequestJson(intError);
                }

                var searchResult = _commandService.SearchPlayers(callerAccountId, query, includeOffline, limit ?? 30, offset ?? 0);
                searchResult["ok"] = true;
                return NoStoreJsonResponse(200, searchResult);
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && StartsWith(adminRelative, "Players/"))
            {
                var accountIdText = adminRelative.Substring("Players/".Length).Trim('/');
                Guid targetAccountId;
                if (!TryParseGuidStrict(accountIdText, out targetAccountId))
                {
                    return BadRequestJson("AccountId must be a valid GUID.");
                }

                Dictionary<string, object> detail;
                string detailError;
                if (!_commandService.TryGetPlayerDetail(targetAccountId, out detail, out detailError))
                {
                    return NoStoreJsonResponse(404, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "NotFound" },
                        { "message", detailError ?? "Account not found." },
                    });
                }

                detail["ok"] = true;
                return NoStoreJsonResponse(200, detail);
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Catalog/Items", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, string> queryParams;
                HttpResponse queryError;
                if (!TryParseQueryParameters(request.Query, out queryParams, out queryError))
                {
                    return queryError;
                }

                string q;
                queryParams.TryGetValue("q", out q);
                string limitText;
                var limit = 50;
                if (queryParams.TryGetValue("limit", out limitText) && !IsNullOrWhiteSpace(limitText))
                {
                    int parsedLimit;
                    if (!int.TryParse(limitText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLimit))
                    {
                        return BadRequestJson("Query parameter 'limit' must be a valid integer.");
                    }
                    limit = parsedLimit;
                }

                var catalog = _commandService.SearchItemsCatalog(q, limit);
                catalog["ok"] = true;
                return NoStoreJsonResponse(200, catalog);
            }

            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Catalog/Missions", StringComparison.OrdinalIgnoreCase))
            {
                var catalog = _commandService.GetMainCampaignMissionsCatalog();
                catalog["ok"] = true;
                return NoStoreJsonResponse(200, catalog);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && StartsWith(adminRelative, "Accounts/"))
            {
                var segments = adminRelative.Substring("Accounts/".Length).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length < 2)
                {
                    return NoStoreJsonResponse(404, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "NotFound" },
                        { "message", "Invalid account action path." },
                    });
                }

                Guid targetAccountId;
                if (!TryParseGuidStrict(segments[0], out targetAccountId))
                {
                    return BadRequestJson("AccountId must be a valid GUID.");
                }

                if (segments.Length == 2 && string.Equals(segments[1], "CareerSlots", StringComparison.OrdinalIgnoreCase))
                {
                    IDictionary body;
                    HttpResponse parseError;
                    if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                    {
                        return parseError;
                    }

                    int? slotLimit;
                    string intError;
                    if (!TryReadStrictOptionalInt(body, "slotLimit", out slotLimit, out intError))
                    {
                        return BadRequestJson(intError);
                    }
                    if (!slotLimit.HasValue)
                    {
                        return BadRequestJson("slotLimit integer is required.");
                    }

                    var result = _commandService.SetAccountCareerSlots(callerAccountId, targetAccountId, slotLimit.Value, "http-ui");
                    return BuildCommandActionResponse(result);
                }

                if (segments.Length == 4 && string.Equals(segments[1], "Careers", StringComparison.OrdinalIgnoreCase))
                {
                    int careerIndex;
                    if (!int.TryParse(segments[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out careerIndex) || careerIndex < 0)
                    {
                        return BadRequestJson("careerIndex must be a non-negative integer.");
                    }

                    var action = segments[3];
                    if (string.Equals(action, "Balance", StringComparison.OrdinalIgnoreCase))
                    {
                        IDictionary body;
                        HttpResponse parseError;
                        if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                        {
                            return parseError;
                        }

                        int? karma;
                        int? nuyen;
                        string intError;
                        if (!TryReadStrictOptionalInt(body, "karma", out karma, out intError))
                        {
                            return BadRequestJson(intError);
                        }
                        if (!TryReadStrictOptionalInt(body, "nuyen", out nuyen, out intError))
                        {
                            return BadRequestJson(intError);
                        }

                        var result = _commandService.SetCharacterBalance(callerAccountId, targetAccountId, careerIndex, karma, nuyen, "http-ui");
                        return BuildCommandActionResponse(result);
                    }

                    if (string.Equals(action, "ResetSkills", StringComparison.OrdinalIgnoreCase))
                    {
                        var result = _commandService.ResetCharacterSkillsAsAdmin(callerAccountId, targetAccountId, careerIndex, "http-ui");
                        return BuildCommandActionResponse(result);
                    }

                    if (string.Equals(action, "AddItem", StringComparison.OrdinalIgnoreCase))
                    {
                        IDictionary body;
                        HttpResponse parseError;
                        if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                        {
                            return parseError;
                        }

                        var itemCode = GetString(body, "itemCode");
                        int? variant;
                        int? count;
                        string intError;
                        if (!TryReadStrictOptionalInt(body, "variant", out variant, out intError))
                        {
                            return BadRequestJson(intError);
                        }
                        if (!TryReadStrictOptionalInt(body, "count", out count, out intError))
                        {
                            return BadRequestJson(intError);
                        }

                        var result = _commandService.AddCharacterItem(callerAccountId, targetAccountId, careerIndex, itemCode, variant, count ?? 1, "http-ui");
                        return BuildCommandActionResponse(result);
                    }
                }
            }

            return NoStoreJsonResponse(404, new Dictionary<string, object>
            {
                { "ok", false },
                { "code", "NotFound" },
                { "message", "Unknown Admin CommandSystem route." },
            });
        }

        private bool TryAuthenticateCommandRequest(
            HttpRequest request,
            out string sessionHash,
            out Guid callerAccountId,
            out SessionAuthMethod authMethod,
            out string error)
        {
            sessionHash = null;
            callerAccountId = Guid.Empty;
            authMethod = SessionAuthMethod.Unknown;
            error = "Missing Authorization Bearer token.";

            var authHeader = request != null ? request.GetHeader("Authorization") : null;
            if (IsNullOrWhiteSpace(authHeader))
            {
                return false;
            }

            var trimmed = authHeader.Trim();
            const string bearerPrefix = "Bearer ";
            if (!trimmed.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "Authorization header must use Bearer scheme.";
                return false;
            }

            sessionHash = trimmed.Substring(bearerPrefix.Length).Trim();
            Guid parsedSessionGuid;
            if (!TryParseGuidStrict(sessionHash, out parsedSessionGuid))
            {
                error = "Invalid session token format.";
                return false;
            }

            string identityHash = null;
            var resolved = false;
            var metaMap = _sessionIdentityMap as ISessionAuthMetadataMap;
            if (metaMap != null)
            {
                resolved = metaMap.TryGetSessionInfo(sessionHash, out identityHash, out authMethod)
                    && !IsNullOrWhiteSpace(identityHash);
            }
            else if (_sessionIdentityMap != null)
            {
                resolved = _sessionIdentityMap.TryGetIdentityForSession(sessionHash, out identityHash)
                    && !IsNullOrWhiteSpace(identityHash);
                authMethod = SessionAuthMethod.Unknown;
            }

            // Do not fall back to unexpiring sessions.json (unknown auth provenance).
            if (!resolved || !TryParseGuidStrict(identityHash, out callerAccountId))
            {
                error = "Session is invalid or expired. Please sign in again.";
                return false;
            }

            error = null;
            return true;
        }

        private void RevokeSingleSession(string sessionHash)
        {
            if (IsNullOrWhiteSpace(sessionHash))
            {
                return;
            }

            try
            {
                var metaMap = _sessionIdentityMap as ISessionAuthMetadataMap;
                if (metaMap != null)
                {
                    metaMap.RemoveSession(sessionHash);
                }
            }
            catch
            {
            }

            try
            {
                if (_userStore != null)
                {
                    _userStore.RemoveSession(sessionHash);
                }
            }
            catch
            {
            }
        }

        private string ResolveCommandRateLimitPeerKey(HttpRequest request, string remoteEndpoint)
        {
            if (HasValidGatewayAuthSecret(request))
            {
                var xff = request.GetHeader("X-Forwarded-For");
                if (!IsNullOrWhiteSpace(xff))
                {
                    var parts = xff.Split(',');
                    if (parts.Length > 0 && !IsNullOrWhiteSpace(parts[0]))
                    {
                        return parts[0].Trim();
                    }
                }
            }

            return ExtractPeerAddressKey(remoteEndpoint);
        }

        private bool IsPeerUnauthRateLimited(string peerKey)
        {
            if (IsNullOrWhiteSpace(peerKey))
            {
                return false;
            }

            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                List<DateTime> hits;
                if (!_commandUnauthFailuresByPeer.TryGetValue(peerKey, out hits) || hits == null)
                {
                    return false;
                }

                PruneOldTimestamps(hits, cutoff);
                if (hits.Count == 0)
                {
                    _commandUnauthFailuresByPeer.Remove(peerKey);
                    return false;
                }

                return hits.Count >= MaxUnauthFailuresPerMinute;
            }
        }

        private void RecordPeerUnauthFailure(string peerKey)
        {
            if (IsNullOrWhiteSpace(peerKey))
            {
                return;
            }

            var now = DateTime.UtcNow;
            var cutoff = now.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                if (_commandUnauthFailuresByPeer.Count >= MaxRateLimitBuckets && !_commandUnauthFailuresByPeer.ContainsKey(peerKey))
                {
                    PruneDictionaryBuckets(_commandUnauthFailuresByPeer, cutoff, MaxRateLimitBuckets);
                }

                List<DateTime> hits;
                if (!_commandUnauthFailuresByPeer.TryGetValue(peerKey, out hits) || hits == null)
                {
                    hits = new List<DateTime>();
                    _commandUnauthFailuresByPeer[peerKey] = hits;
                }

                PruneOldTimestamps(hits, cutoff);
                hits.Add(now);
            }
        }

        private bool IsAccountForbiddenRateLimited(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return false;
            }

            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                List<DateTime> hits;
                if (!_commandAdminForbiddenByAccount.TryGetValue(accountId, out hits) || hits == null)
                {
                    return false;
                }

                PruneOldTimestamps(hits, cutoff);
                if (hits.Count == 0)
                {
                    _commandAdminForbiddenByAccount.Remove(accountId);
                    return false;
                }

                return hits.Count >= MaxAdminForbiddenPerMinute;
            }
        }

        private void RecordAccountForbiddenFailure(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var cutoff = now.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                if (_commandAdminForbiddenByAccount.Count >= MaxRateLimitBuckets && !_commandAdminForbiddenByAccount.ContainsKey(accountId))
                {
                    PruneDictionaryBuckets(_commandAdminForbiddenByAccount, cutoff, MaxRateLimitBuckets);
                }

                List<DateTime> hits;
                if (!_commandAdminForbiddenByAccount.TryGetValue(accountId, out hits) || hits == null)
                {
                    hits = new List<DateTime>();
                    _commandAdminForbiddenByAccount[accountId] = hits;
                }

                PruneOldTimestamps(hits, cutoff);
                hits.Add(now);
            }
        }

        private static void PruneDictionaryBuckets<TKey>(Dictionary<TKey, List<DateTime>> map, DateTime cutoff, int maxCapacity)
        {
            var emptyKeys = new List<TKey>();
            foreach (var kvp in map)
            {
                var list = kvp.Value;
                if (list == null)
                {
                    emptyKeys.Add(kvp.Key);
                    continue;
                }
                PruneOldTimestamps(list, cutoff);
                if (list.Count == 0)
                {
                    emptyKeys.Add(kvp.Key);
                }
            }

            for (var i = 0; i < emptyKeys.Count; i++)
            {
                map.Remove(emptyKeys[i]);
            }

            if (map.Count >= maxCapacity)
            {
                map.Clear();
            }
        }

        private static void PruneOldTimestamps(List<DateTime> list, DateTime cutoff)
        {
            var i = 0;
            while (i < list.Count && list[i] < cutoff)
            {
                i++;
            }
            if (i > 0)
            {
                list.RemoveRange(0, i);
            }
        }

        private static string ExtractPeerAddressKey(string remoteEndpoint)
        {
            if (IsNullOrWhiteSpace(remoteEndpoint))
            {
                return "unknown";
            }

            var trimmed = remoteEndpoint.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                var close = trimmed.IndexOf(']');
                if (close > 1)
                {
                    return trimmed.Substring(1, close - 1);
                }
            }

            var colon = trimmed.LastIndexOf(':');
            return colon > 0 ? trimmed.Substring(0, colon) : trimmed;
        }

        private void LogCommandAuthDenied(string remoteEndpoint, string path, Guid accountId, SessionAuthMethod authMethod, string reason)
        {
            if (_logger == null)
            {
                return;
            }

            try
            {
                var payload = new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "command-api-auth-denied",
                    peer = remoteEndpoint ?? string.Empty,
                    path = path ?? string.Empty,
                    accountId = accountId != Guid.Empty ? accountId.ToString("D") : string.Empty,
                    authMethod = authMethod.ToString(),
                    reason = reason ?? string.Empty,
                };
                _logger.Log(payload);
                _logger.LogAdmin(payload);
            }
            catch
            {
            }
        }

        private static HttpResponse BuildCommandActionResponse(ServerCommandService.CommandActionResult result)
        {
            if (result == null)
            {
                return NoStoreJsonResponse(500, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", "Command execution failed." },
                });
            }

            var payload = new Dictionary<string, object>
            {
                { "ok", result.Success },
                { "message", result.Message ?? string.Empty },
            };

            if (result.Data != null)
            {
                foreach (var kvp in result.Data)
                {
                    payload[kvp.Key] = kvp.Value;
                }
            }

            var status = result.Success ? 200 : (result.StatusCode > 0 ? result.StatusCode : 400);
            return NoStoreJsonResponse(status, payload);
        }

        private static HttpResponse BadRequestJson(string message)
        {
            return NoStoreJsonResponse(400, new Dictionary<string, object>
            {
                { "ok", false },
                { "code", "BadRequest" },
                { "message", message ?? "Invalid request." },
            });
        }

        private static HttpResponse NoStoreJsonResponse(int statusCode, object payload)
        {
            var response = JsonResponse(statusCode, payload);
            response.ExtraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Cache-Control", "no-store, no-cache, must-revalidate" },
                { "Pragma", "no-cache" },
            };
            return response;
        }

        private static bool TryReadJsonBody(byte[] bodyBytes, bool allowEmpty, out IDictionary dict, out HttpResponse errorResponse)
        {
            dict = null;
            errorResponse = null;

            if (bodyBytes == null || bodyBytes.Length == 0)
            {
                if (allowEmpty)
                {
                    dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    return true;
                }

                errorResponse = BadRequestJson("JSON object request body is required.");
                return false;
            }

            var rawText = Encoding.UTF8.GetString(bodyBytes);
            if (IsNullOrWhiteSpace(rawText))
            {
                if (allowEmpty)
                {
                    dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    return true;
                }

                errorResponse = BadRequestJson("JSON object request body is required.");
                return false;
            }

            try
            {
                var parsed = Json.DeserializeObject(rawText);
                dict = parsed as IDictionary;
                if (dict == null)
                {
                    errorResponse = BadRequestJson("Request body must be a JSON object.");
                    return false;
                }

                return true;
            }
            catch
            {
                errorResponse = BadRequestJson("Malformed JSON request body.");
                return false;
            }
        }

        private static bool TryReadStrictOptionalInt(IDictionary dict, string key, out int? value, out string error)
        {
            value = null;
            error = null;

            if (dict == null || IsNullOrWhiteSpace(key) || !dict.Contains(key))
            {
                return true;
            }

            var raw = dict[key];
            if (raw == null)
            {
                return true;
            }

            if (raw is int)
            {
                value = (int)raw;
                return true;
            }

            if (raw is long)
            {
                var l = (long)raw;
                if (l < int.MinValue || l > int.MaxValue)
                {
                    error = "Field '" + key + "' is out of 32-bit integer range.";
                    return false;
                }
                value = (int)l;
                return true;
            }

            if (raw is decimal)
            {
                var dec = (decimal)raw;
                if (dec < int.MinValue || dec > int.MaxValue || Math.Truncate(dec) != dec)
                {
                    error = "Field '" + key + "' must be an integer.";
                    return false;
                }
                value = (int)dec;
                return true;
            }

            if (raw is double)
            {
                var d = (double)raw;
                if (double.IsNaN(d) || double.IsInfinity(d) || d < int.MinValue || d > int.MaxValue || Math.Floor(d) != d)
                {
                    error = "Field '" + key + "' must be an integer.";
                    return false;
                }
                value = (int)d;
                return true;
            }

            error = "Field '" + key + "' must be an integer.";
            return false;
        }

        private static bool TryReadStrictOptionalBool(IDictionary dict, string key, bool defaultValue, out bool value, out string error)
        {
            value = defaultValue;
            error = null;

            if (dict == null || IsNullOrWhiteSpace(key) || !dict.Contains(key))
            {
                return true;
            }

            var raw = dict[key];
            if (raw == null)
            {
                return true;
            }

            if (raw is bool)
            {
                value = (bool)raw;
                return true;
            }

            error = "Field '" + key + "' must be a boolean.";
            return false;
        }

        private static bool TryParseQueryParameters(string query, out Dictionary<string, string> result, out HttpResponse errorResponse)
        {
            result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            errorResponse = null;

            if (IsNullOrWhiteSpace(query))
            {
                return true;
            }

            try
            {
                var trimmed = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
                var pairs = trimmed.Split('&');
                for (var i = 0; i < pairs.Length; i++)
                {
                    var pair = pairs[i];
                    if (IsNullOrWhiteSpace(pair)) continue;
                    var eq = pair.IndexOf('=');
                    if (eq < 0)
                    {
                        result[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
                    }
                    else
                    {
                        var key = Uri.UnescapeDataString(pair.Substring(0, eq).Replace('+', ' '));
                        var val = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                        result[key] = val;
                    }
                }
                return true;
            }
            catch (UriFormatException)
            {
                errorResponse = BadRequestJson("Invalid URL-encoded query parameter.");
                return false;
            }
        }

        private static bool TryParseGuidStrict(string value, out Guid parsed)
        {
            parsed = Guid.Empty;
            if (IsNullOrWhiteSpace(value))
            {
                return false;
            }

            try
            {
                parsed = new Guid(value.Trim());
                return parsed != Guid.Empty;
            }
            catch
            {
                parsed = Guid.Empty;
                return false;
            }
        }
    }
}
