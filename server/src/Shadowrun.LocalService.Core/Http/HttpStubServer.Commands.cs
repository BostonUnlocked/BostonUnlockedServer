using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;
using Shadowrun.LocalService.Core.Commands;
using Shadowrun.LocalService.Core.Persistence;

namespace Shadowrun.LocalService.Core.Http
{
    public sealed partial class HttpStubServer
    {
        private const string CommandApiPrefix = "/CommandSystem/Api/v1/";
        private const int MaxAuthFailuresPerMinute = 20;

        private readonly object _commandAuthRateLimitLock = new object();
        private readonly Dictionary<string, List<DateTime>> _commandAuthFailuresByPeer = new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);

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

            var peerKey = ExtractPeerAddressKey(remoteEndpoint);
            if (IsCommandAuthRateLimited(peerKey))
            {
                return NoStoreJsonResponse(429, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "TooManyRequests" },
                    { "message", "Too many authentication failures. Please wait a minute and try again." },
                });
            }

            // Require Authorization: Bearer <SessionHash> header (never query params).
            string sessionHash;
            Guid callerAccountId;
            SessionAuthMethod authMethod;
            string authError;
            if (!TryAuthenticateCommandRequest(request, out sessionHash, out callerAccountId, out authMethod, out authError))
            {
                RecordCommandAuthFailure(peerKey);
                LogCommandAuthDenied(remoteEndpoint, normalizedPath, Guid.Empty, SessionAuthMethod.Unknown, authError);
                return NoStoreJsonResponse(401, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "Unauthorized" },
                    { "message", authError ?? "Authentication required." },
                });
            }

            var relative = normalizedPath.Substring(CommandApiPrefix.Length);
            var method = request.Method ?? "GET";

            // Common & Player endpoints (any valid authenticated session)
            if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Capabilities", StringComparison.OrdinalIgnoreCase))
            {
                var caps = _commandService.GetCapabilities(callerAccountId, authMethod);
                caps["ok"] = true;
                return NoStoreJsonResponse(200, caps);
            }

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

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/BugReport", StringComparison.OrdinalIgnoreCase))
            {
                var body = TryParseJsonDictionary(request.BodyBytes);
                var message = GetString(body, "message");
                var channel = GetString(body, "channel");
                var contextNote = GetString(body, "contextNote");
                var result = _commandService.SubmitBugReport(callerAccountId, channel, message, contextNote, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/AccountName", StringComparison.OrdinalIgnoreCase))
            {
                var body = TryParseJsonDictionary(request.BodyBytes);
                var displayName = GetString(body, "displayName");
                var result = _commandService.SetAccountDisplayName(callerAccountId, displayName, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/ResetSkills", StringComparison.OrdinalIgnoreCase))
            {
                var body = TryParseJsonDictionary(request.BodyBytes);
                var careerIndex = TryGetOptionalInt(body, "careerIndex");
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
                var body = TryParseJsonDictionary(request.BodyBytes);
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
                var commandService = _commandService;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        Thread.Sleep(150);
                        commandService.ExecuteConfirmedAccountDeletion(callerAccountId, identityHash, string.Empty, "http-ui");
                    }
                    catch
                    {
                    }
                });

                return NoStoreJsonResponse(200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "message", "Account deletion confirmed. Your account is being deleted and all active sessions will be disconnected." },
                });
            }

            // Admin endpoints — strictly fail-closed credential-verified admin check.
            if (StartsWith(relative, "Admin/"))
            {
                string denyReason;
                if (!_commandService.IsHttpAdminAuthorized(callerAccountId, authMethod, out denyReason))
                {
                    RecordCommandAuthFailure(peerKey);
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
                var body = TryParseJsonDictionary(request.BodyBytes);
                var message = GetString(body, "message");
                var result = _commandService.BroadcastAnnouncement(callerAccountId, message, "http-ui");
                return BuildCommandActionResponse(result);
            }

            // Strictly self-only: resolves target exclusively from authenticated callerAccountId.
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Self/SetMission", StringComparison.OrdinalIgnoreCase))
            {
                var body = TryParseJsonDictionary(request.BodyBytes);
                var careerIndex = TryGetOptionalInt(body, "careerIndex");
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
                        return NoStoreJsonResponse(400, new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "InvalidState" },
                            { "message", "State must be 'ReadyToPlay' or 'Available'." },
                        });
                    }
                }

                var result = _commandService.SetSelfAvailableMission(callerAccountId, careerIndex, missionId, desiredState, "http-ui");
                return BuildCommandActionResponse(result);
            }

            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(adminRelative, "Players/Search", StringComparison.OrdinalIgnoreCase))
            {
                var body = TryParseJsonDictionary(request.BodyBytes);
                var query = GetString(body, "query");
                var includeOffline = TryGetOptionalBool(body, "includeOffline", true);
                var limit = TryGetOptionalInt(body, "limit") ?? 30;
                var offset = TryGetOptionalInt(body, "offset") ?? 0;
                var searchResult = _commandService.SearchPlayers(callerAccountId, query, includeOffline, limit, offset);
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
                    return NoStoreJsonResponse(400, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "InvalidAccountId" },
                        { "message", "AccountId must be a valid GUID." },
                    });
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
                var queryParams = ParseQueryParameters(request.Query);
                string q;
                queryParams.TryGetValue("q", out q);
                string limitText;
                var limit = 50;
                if (queryParams.TryGetValue("limit", out limitText))
                {
                    int parsedLimit;
                    if (int.TryParse(limitText, out parsedLimit))
                    {
                        limit = parsedLimit;
                    }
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

            // Target account & career mutations:
            // POST Admin/Accounts/{accountId}/CareerSlots
            // POST Admin/Accounts/{accountId}/Careers/{careerIndex}/Balance
            // POST Admin/Accounts/{accountId}/Careers/{careerIndex}/ResetSkills
            // POST Admin/Accounts/{accountId}/Careers/{careerIndex}/AddItem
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
                    return NoStoreJsonResponse(400, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "code", "InvalidAccountId" },
                        { "message", "AccountId must be a valid GUID." },
                    });
                }

                var body = TryParseJsonDictionary(request.BodyBytes);

                if (segments.Length == 2 && string.Equals(segments[1], "CareerSlots", StringComparison.OrdinalIgnoreCase))
                {
                    var slotLimit = TryGetOptionalInt(body, "slotLimit");
                    if (!slotLimit.HasValue)
                    {
                        return NoStoreJsonResponse(400, new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "InvalidRequest" },
                            { "message", "slotLimit integer is required." },
                        });
                    }

                    var result = _commandService.SetAccountCareerSlots(callerAccountId, targetAccountId, slotLimit.Value, "http-ui");
                    return BuildCommandActionResponse(result);
                }

                if (segments.Length == 4 && string.Equals(segments[1], "Careers", StringComparison.OrdinalIgnoreCase))
                {
                    int careerIndex;
                    if (!int.TryParse(segments[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out careerIndex) || careerIndex < 0)
                    {
                        return NoStoreJsonResponse(400, new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "code", "InvalidCareerIndex" },
                            { "message", "careerIndex must be a non-negative integer." },
                        });
                    }

                    var action = segments[3];
                    if (string.Equals(action, "Balance", StringComparison.OrdinalIgnoreCase))
                    {
                        var karma = TryGetOptionalInt(body, "karma");
                        var nuyen = TryGetOptionalInt(body, "nuyen");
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
                        var itemCode = GetString(body, "itemCode");
                        var variant = TryGetOptionalInt(body, "variant");
                        var count = TryGetOptionalInt(body, "count") ?? 1;
                        var result = _commandService.AddCharacterItem(callerAccountId, targetAccountId, careerIndex, itemCode, variant, count, "http-ui");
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
            if (IsNullOrWhiteSpace(sessionHash))
            {
                error = "Empty Bearer token.";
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

            if (!resolved && _userStore != null)
            {
                if (_userStore.TryGetIdentityForSession(sessionHash, out identityHash) && !IsNullOrWhiteSpace(identityHash))
                {
                    resolved = true;
                    // Persisted legacy session without in-memory auth provenance -> Unknown (allowed for Player endpoints, rejected for Admin endpoints).
                    authMethod = SessionAuthMethod.Unknown;
                }
            }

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

        private bool IsCommandAuthRateLimited(string peerKey)
        {
            if (IsNullOrWhiteSpace(peerKey))
            {
                return false;
            }

            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                List<DateTime> hits;
                if (!_commandAuthFailuresByPeer.TryGetValue(peerKey, out hits) || hits == null)
                {
                    return false;
                }

                PruneOldTimestamps(hits, cutoff);
                return hits.Count >= MaxAuthFailuresPerMinute;
            }
        }

        private void RecordCommandAuthFailure(string peerKey)
        {
            if (IsNullOrWhiteSpace(peerKey))
            {
                return;
            }

            var now = DateTime.UtcNow;
            var cutoff = now.AddMinutes(-1);
            lock (_commandAuthRateLimitLock)
            {
                List<DateTime> hits;
                if (!_commandAuthFailuresByPeer.TryGetValue(peerKey, out hits) || hits == null)
                {
                    hits = new List<DateTime>();
                    _commandAuthFailuresByPeer[peerKey] = hits;
                }

                PruneOldTimestamps(hits, cutoff);
                hits.Add(now);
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

            return NoStoreJsonResponse(result.Success ? 200 : 400, payload);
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

        private static int? TryGetOptionalInt(IDictionary dict, string key)
        {
            if (dict == null || IsNullOrWhiteSpace(key) || !dict.Contains(key))
            {
                return null;
            }

            var raw = dict[key];
            if (raw == null)
            {
                return null;
            }

            if (raw is int) return (int)raw;
            if (raw is long)
            {
                var l = (long)raw;
                if (l >= int.MinValue && l <= int.MaxValue) return (int)l;
                return null;
            }
            if (raw is double)
            {
                var d = (double)raw;
                if (d >= int.MinValue && d <= int.MaxValue) return (int)d;
                return null;
            }
            if (raw is decimal)
            {
                var dec = (decimal)raw;
                if (dec >= int.MinValue && dec <= int.MaxValue) return (int)dec;
                return null;
            }
            var str = raw as string;
            int parsed;
            if (!IsNullOrWhiteSpace(str) && int.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }

            return null;
        }

        private static bool TryGetOptionalBool(IDictionary dict, string key, bool defaultValue)
        {
            if (dict == null || IsNullOrWhiteSpace(key) || !dict.Contains(key))
            {
                return defaultValue;
            }

            var raw = dict[key];
            if (raw == null)
            {
                return defaultValue;
            }

            if (raw is bool) return (bool)raw;
            var str = raw as string;
            bool parsed;
            if (!IsNullOrWhiteSpace(str) && bool.TryParse(str.Trim(), out parsed))
            {
                return parsed;
            }

            return defaultValue;
        }

        private static Dictionary<string, string> ParseQueryParameters(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (IsNullOrWhiteSpace(query))
            {
                return result;
            }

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

            return result;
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
