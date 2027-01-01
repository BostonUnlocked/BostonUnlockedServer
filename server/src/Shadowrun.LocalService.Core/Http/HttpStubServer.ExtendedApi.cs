using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using Shadowrun.LocalService.Core.Commands;
using Shadowrun.LocalService.Core.Levels;
using Shadowrun.LocalService.Core.Persistence;
using Shadowrun.LocalService.Core.Protocols;

namespace Shadowrun.LocalService.Core.Http
{
    public sealed partial class HttpStubServer
    {
        private static readonly object GmCatalogCacheLock = new object();
        private static object[] _cachedGmCatalogTemplates;
        private static string _cachedGmCatalogSourceDir;

        private void CaptureClientCapabilityHeaders(HttpRequest request, Guid callerAccountId)
        {
            if (request == null || request.Headers == null || callerAccountId == Guid.Empty)
            {
                return;
            }

            string clientVersion = null;
            string clientCaps = null;
            request.Headers.TryGetValue("X-BR-Client-Version", out clientVersion);
            request.Headers.TryGetValue("X-BR-Capabilities", out clientCaps);

            if (!IsNullOrWhiteSpace(clientVersion) || !IsNullOrWhiteSpace(clientCaps))
            {
                ClientCapabilityRegistry.Shared.RegisterHttpClientHeaders(callerAccountId, clientVersion, clientCaps);
            }
        }

        private HttpResponse TryServeExtendedCommandRoutes(
            HttpRequest request,
            string method,
            string relative,
            Guid callerAccountId,
            SessionAuthMethod authMethod)
        {
            // Spectate privacy opt-out is available to any verified player
            if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                && string.Equals(relative, "Player/SpectatePreference", StringComparison.OrdinalIgnoreCase))
            {
                IDictionary body;
                HttpResponse parseError;
                if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                {
                    return parseError;
                }

                var allow = GetBoolFromDict(body, "allowFriendsToSpectate", true);
                return NoStoreJsonResponse(200, _commandService.SetAllowFriendsToSpectate(callerAccountId, allow));
            }

            // Route matching for extended features (all Admin-gated while RequireAdminForExtendedFeatures == true)
            var isPartyCaps = string.Equals(relative, "Party/Capabilities", StringComparison.OrdinalIgnoreCase);
            var isSpectate = StartsWith(relative, "Spectate/");
            var isMatchLobbies = string.Equals(relative, "MatchLobbies", StringComparison.OrdinalIgnoreCase)
                || StartsWith(relative, "MatchLobbies/");
            var isGm = StartsWith(relative, "Gm/");
            var isCustomLevels = string.Equals(relative, "CustomLevels", StringComparison.OrdinalIgnoreCase)
                || StartsWith(relative, "CustomLevels/");

            if (!isPartyCaps && !isSpectate && !isMatchLobbies && !isGm && !isCustomLevels)
            {
                return null;
            }

            string requiredFeature = null;
            if (isSpectate) requiredFeature = ExtendedFeatureNames.Spectate;
            else if (isGm) requiredFeature = ExtendedFeatureNames.GameMaster;
            else if (isCustomLevels) requiredFeature = ExtendedFeatureNames.CustomLevels;

            string denyReason;
            if (!_commandService.IsExtendedFeatureAuthorized(callerAccountId, authMethod, requiredFeature, out denyReason))
            {
                return NoStoreJsonResponse(403, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "ExtendedFeatureForbidden" },
                    { "message", denyReason ?? "Not authorized for extended client features." },
                });
            }

            // --- Phase 0: Party Capabilities ---
            if (isPartyCaps && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                return NoStoreJsonResponse(200, _commandService.GetPartyCapabilities(callerAccountId));
            }

            // --- Phase 1: Spectator Mode ---
            if (isSpectate)
            {
                var extRuntime = _commandService.GetExtendedMissionRuntime();
                if (extRuntime == null)
                {
                    return NoStoreJsonResponse(503, new Dictionary<string, object> { { "ok", false }, { "code", "RuntimeUnavailable" }, { "message", "Mission runtime bridge is unavailable." } });
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "Spectate/Targets", StringComparison.OrdinalIgnoreCase))
                {
                    var isAdmin = _commandService.IsAccountAdminById(callerAccountId);
                    return NoStoreJsonResponse(200, extRuntime.GetSpectateTargets(callerAccountId, isAdmin));
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "Spectate/Join", StringComparison.OrdinalIgnoreCase))
                {
                    IDictionary body;
                    HttpResponse parseError;
                    if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                    {
                        return parseError;
                    }

                    Guid targetId;
                    TryParseGuidStrict(GetString(body, "targetAccountId"), out targetId);
                    var sessionId = GetString(body, "sessionId");
                    var res = extRuntime.JoinSpectate(callerAccountId, targetId, sessionId);
                    return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "Spectate/Leave", StringComparison.OrdinalIgnoreCase))
                {
                    IDictionary body;
                    HttpResponse parseError;
                    if (!TryReadJsonBody(request.BodyBytes, true, out body, out parseError))
                    {
                        return parseError;
                    }

                    var sessionId = body != null ? GetString(body, "sessionId") : null;
                    return NoStoreJsonResponse(200, extRuntime.LeaveSpectate(callerAccountId, sessionId));
                }

                return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Unknown Spectate endpoint." } });
            }

            // --- Phase 2 & 3: 5-Slot (4v1) Extended Match Lobbies ---
            if (isMatchLobbies)
            {
                var extRuntime = _commandService.GetExtendedMissionRuntime();
                if (extRuntime == null)
                {
                    return NoStoreJsonResponse(503, new Dictionary<string, object> { { "ok", false }, { "code", "RuntimeUnavailable" }, { "message", "Mission runtime bridge is unavailable." } });
                }

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "MatchLobbies", StringComparison.OrdinalIgnoreCase))
                {
                    return NoStoreJsonResponse(200, extRuntime.GetMatchLobbies(callerAccountId));
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    IDictionary body;
                    HttpResponse parseError;
                    if (!TryReadJsonBody(request.BodyBytes, true, out body, out parseError))
                    {
                        return parseError;
                    }

                    var lobbyId = body != null ? GetString(body, "lobbyId") : null;

                    if (string.Equals(relative, "MatchLobbies/Create", StringComparison.OrdinalIgnoreCase))
                    {
                        var mode = body != null ? GetString(body, "mode") : "Adversarial";
                        var mapName = body != null ? GetString(body, "mapName") : null;
                        var importParty = body != null && GetBoolFromDict(body, "importParty", true);
                        var rules = ToStringObjectDictionary(body != null ? body["rules"] as IDictionary : null);
                        var res = extRuntime.CreateMatchLobby(callerAccountId, mode, mapName, importParty, rules);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Invite", StringComparison.OrdinalIgnoreCase))
                    {
                        Guid targetId;
                        TryParseGuidStrict(body != null ? GetString(body, "targetAccountId") : null, out targetId);
                        var role = body != null ? GetString(body, "role") : "runner";
                        var res = extRuntime.InviteToMatchLobby(callerAccountId, lobbyId, targetId, role);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Respond", StringComparison.OrdinalIgnoreCase))
                    {
                        var accept = body != null && GetBoolFromDict(body, "accept", false);
                        var res = extRuntime.RespondToMatchLobby(callerAccountId, lobbyId, accept);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Update", StringComparison.OrdinalIgnoreCase))
                    {
                        var mapName = body != null ? GetString(body, "mapName") : null;
                        var rules = ToStringObjectDictionary(body != null ? body["rules"] as IDictionary : null);
                        Guid assignAccountId;
                        TryParseGuidStrict(body != null ? GetString(body, "assignAccountId") : null, out assignAccountId);
                        var assignRole = body != null ? GetString(body, "assignRole") : null;
                        var res = extRuntime.UpdateMatchLobby(callerAccountId, lobbyId, mapName, rules, assignAccountId, assignRole);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Ready", StringComparison.OrdinalIgnoreCase))
                    {
                        var ready = body != null && GetBoolFromDict(body, "ready", true);
                        var res = extRuntime.SetMatchLobbyReady(callerAccountId, lobbyId, ready);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Leave", StringComparison.OrdinalIgnoreCase))
                    {
                        var res = extRuntime.LeaveMatchLobby(callerAccountId, lobbyId);
                        return NoStoreJsonResponse(200, res);
                    }

                    if (string.Equals(relative, "MatchLobbies/Launch", StringComparison.OrdinalIgnoreCase))
                    {
                        var res = extRuntime.LaunchMatchLobby(callerAccountId, lobbyId);
                        return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                    }
                }

                return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Unknown MatchLobbies endpoint." } });
            }

            // --- Phase 3: Game Master Mode ---
            if (isGm)
            {
                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "Gm/Catalog", StringComparison.OrdinalIgnoreCase))
                {
                    var templates = LoadGmCatalogTemplates(_options != null ? _options.StaticDataDir : null);
                    return NoStoreJsonResponse(200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "templates", templates },
                    });
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "Gm/Command", StringComparison.OrdinalIgnoreCase))
                {
                    var extRuntime = _commandService.GetExtendedMissionRuntime();
                    if (extRuntime == null)
                    {
                        return NoStoreJsonResponse(503, new Dictionary<string, object> { { "ok", false }, { "code", "RuntimeUnavailable" }, { "message", "Mission runtime bridge is unavailable." } });
                    }

                    IDictionary body;
                    HttpResponse parseError;
                    if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                    {
                        return parseError;
                    }

                    var action = GetString(body, "action");
                    var payload = ToStringObjectDictionary(body);
                    var res = extRuntime.ExecuteGmCommandFromHttp(callerAccountId, action, payload);
                    return NoStoreJsonResponse(GetBoolFromDict(res, "ok", false) ? 200 : 400, res);
                }

                return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Unknown GM endpoint." } });
            }

            // --- Phase 4: Custom Levels ---
            if (isCustomLevels)
            {
                var registry = CustomLevelRegistry.Shared ?? new CustomLevelRegistry(_options, _logger);
                var isAdmin = _commandService.IsAccountAdminById(callerAccountId);

                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "CustomLevels", StringComparison.OrdinalIgnoreCase))
                {
                    var list = registry.ListLevels(callerAccountId, isAdmin);
                    var dtos = new List<object>(list.Count);
                    for (var i = 0; i < list.Count; i++)
                    {
                        dtos.Add(CustomLevelRegistry.ToDto(list[i]));
                    }
                    return NoStoreJsonResponse(200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "levels", dtos.ToArray() },
                    });
                }

                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(relative, "CustomLevels", StringComparison.OrdinalIgnoreCase))
                {
                    var rawSource = request.BodyBytes != null && request.BodyBytes.Length > 0
                        ? Encoding.UTF8.GetString(request.BodyBytes)
                        : string.Empty;
                    var authorName = _commandService.GetAccountDisplayName(callerAccountId);
                    var res = registry.UploadAndCompile(callerAccountId, authorName, null, rawSource, isAdmin);
                    var statusCode = GetBoolFromDict(res, "ok", false)
                        ? 200
                        : (string.Equals(GetString(res, "code"), "Forbidden", StringComparison.OrdinalIgnoreCase) ? 403 : 400);
                    return NoStoreJsonResponse(statusCode, res);
                }

                // Sub-routes: CustomLevels/{id}, CustomLevels/{id}/Pack, CustomLevels/{id}/Status, CustomLevels/{id}/Delete
                if (StartsWith(relative, "CustomLevels/"))
                {
                    var tail = relative.Substring("CustomLevels/".Length);
                    var slash = tail.IndexOf('/');
                    var levelId = slash >= 0 ? tail.Substring(0, slash) : tail;
                    var subAction = slash >= 0 ? tail.Substring(slash + 1) : string.Empty;

                    if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(subAction))
                    {
                        var meta = registry.GetMetadata(levelId);
                        if (meta == null)
                        {
                            return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Custom level not found." } });
                        }
                        if (!CustomLevelRegistry.CanCallerRead(meta, callerAccountId, isAdmin))
                        {
                            return NoStoreJsonResponse(403, new Dictionary<string, object> { { "ok", false }, { "code", "Forbidden" }, { "message", "This custom level is not published." } });
                        }
                        return NoStoreJsonResponse(200, new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "level", CustomLevelRegistry.ToDto(meta) },
                            { "sourceJson", registry.GetSourceJson(levelId) ?? string.Empty },
                        });
                    }

                    if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(subAction, "Pack", StringComparison.OrdinalIgnoreCase))
                    {
                        var meta = registry.GetMetadata(levelId);
                        if (meta == null)
                        {
                            return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Custom level not found." } });
                        }
                        if (!CustomLevelRegistry.CanCallerRead(meta, callerAccountId, isAdmin))
                        {
                            return NoStoreJsonResponse(403, new Dictionary<string, object> { { "ok", false }, { "code", "Forbidden" }, { "message", "This custom level is not published." } });
                        }
                        byte[] packBytes;
                        string sha12;
                        if (!registry.TryGetPackBytes(levelId, out packBytes, out sha12))
                        {
                            return NoStoreJsonResponse(404, new Dictionary<string, object> { { "ok", false }, { "code", "NotFound" }, { "message", "Compiled custom level pack not found." } });
                        }

                        var resp = new HttpResponse
                        {
                            StatusCode = 200,
                            ReasonPhrase = "OK",
                            ContentType = "application/octet-stream",
                            BodyBytes = packBytes,
                            ExtraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        };
                        resp.ExtraHeaders["Cache-Control"] = "no-store";
                        if (!IsNullOrWhiteSpace(sha12))
                        {
                            resp.ExtraHeaders["ETag"] = "\"" + sha12 + "\"";
                        }
                        return resp;
                    }

                    if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(subAction, "Status", StringComparison.OrdinalIgnoreCase))
                    {
                        IDictionary body;
                        HttpResponse parseError;
                        if (!TryReadJsonBody(request.BodyBytes, false, out body, out parseError))
                        {
                            return parseError;
                        }
                        var status = GetString(body, "status");
                        var res = registry.SetStatus(levelId, status, callerAccountId, isAdmin);
                        var statusCode = GetBoolFromDict(res, "ok", false)
                            ? 200
                            : (string.Equals(GetString(res, "code"), "Forbidden", StringComparison.OrdinalIgnoreCase) ? 403 : 400);
                        return NoStoreJsonResponse(statusCode, res);
                    }

                    if ((string.Equals(method, "DELETE", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(subAction))
                        || (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && string.Equals(subAction, "Delete", StringComparison.OrdinalIgnoreCase)))
                    {
                        var res = registry.DeleteLevel(levelId, callerAccountId, isAdmin);
                        var code = GetString(res, "code");
                        var statusCode = GetBoolFromDict(res, "ok", false)
                            ? 200
                            : (string.Equals(code, "Forbidden", StringComparison.OrdinalIgnoreCase) ? 403 : 404);
                        return NoStoreJsonResponse(statusCode, res);
                    }
                }
            }

            return null;
        }

        private static object[] LoadGmCatalogTemplates(string staticDataDir)
        {
            lock (GmCatalogCacheLock)
            {
                if (_cachedGmCatalogTemplates != null && string.Equals(_cachedGmCatalogSourceDir, staticDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedGmCatalogTemplates;
                }

                var list = new List<object>();
                try
                {
                    if (!IsNullOrWhiteSpace(staticDataDir))
                    {
                        var agentPath = Path.Combine(staticDataDir, "agent.json");
                        if (File.Exists(agentPath))
                        {
                            var ser = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                            var root = ser.DeserializeObject(File.ReadAllText(agentPath, Encoding.UTF8)) as Dictionary<string, object>;
                            var candidates = new List<Dictionary<string, object>>();

                            // Official server/static-data/agent.json schema: Components[*].CharacterData.Components[*]
                            object topComponentsObj;
                            if (root != null && root.TryGetValue("Components", out topComponentsObj))
                            {
                                var topArr = topComponentsObj as object[] ?? (topComponentsObj is ArrayList ? ((ArrayList)topComponentsObj).ToArray() : null);
                                if (topArr != null)
                                {
                                    for (var c = 0; c < topArr.Length; c++)
                                    {
                                        var comp = topArr[c] as Dictionary<string, object>;
                                        if (comp == null) continue;
                                        object charDataObj;
                                        if (!comp.TryGetValue("CharacterData", out charDataObj)) continue;
                                        var charData = charDataObj as Dictionary<string, object>;
                                        if (charData == null) continue;
                                        object innerObj;
                                        if (!charData.TryGetValue("Components", out innerObj)) continue;
                                        var innerArr = innerObj as object[] ?? (innerObj is ArrayList ? ((ArrayList)innerObj).ToArray() : null);
                                        if (innerArr == null) continue;
                                        for (var j = 0; j < innerArr.Length; j++)
                                        {
                                            var entry = innerArr[j] as Dictionary<string, object>;
                                            if (entry != null) candidates.Add(entry);
                                        }
                                    }
                                }
                            }

                            for (var i = 0; i < candidates.Count && list.Count < 250; i++)
                            {
                                var t = candidates[i];
                                var id = GetString(t, "Id") ?? GetString(t, "ID");
                                var name = GetString(t, "InternalName") ?? GetString(t, "Name") ?? GetString(t, "TechnicalName") ?? string.Empty;
                                ulong parsedId;
                                if (IsNullOrWhiteSpace(id) || !ulong.TryParse(id, out parsedId) || parsedId == 0UL || IsNullOrWhiteSpace(name))
                                {
                                    continue;
                                }

                                // Skip internal player, interactive, dummy, and trigger templates
                                if (name.IndexOf("Player", StringComparison.OrdinalIgnoreCase) >= 0
                                    || name.IndexOf("Interactive", StringComparison.OrdinalIgnoreCase) >= 0
                                    || name.IndexOf("Dummy", StringComparison.OrdinalIgnoreCase) >= 0
                                    || name.IndexOf("Trigger", StringComparison.OrdinalIgnoreCase) >= 0
                                    || name.IndexOf("Henchman", StringComparison.OrdinalIgnoreCase) >= 0
                                    || name.IndexOf("Loot", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    continue;
                                }

                                var faction = ClassifyGmFaction(name);
                                list.Add(new Dictionary<string, object>
                                {
                                    { "templateId", id },
                                    { "name", name },
                                    { "faction", faction },
                                });
                            }
                        }
                    }
                }
                catch
                {
                }

                // Always include a few reliable fallback archetypes if agent.json parsing produced none
                if (list.Count == 0)
                {
                    list.Add(new Dictionary<string, object> { { "templateId", "0" }, { "name", "Grunt (Role)" }, { "faction", "Gangers" } });
                }

                _cachedGmCatalogTemplates = list.ToArray();
                _cachedGmCatalogSourceDir = staticDataDir;
                return _cachedGmCatalogTemplates;
            }
        }

        private static string ClassifyGmFaction(string name)
        {
            if (IsNullOrWhiteSpace(name)) return "Other";
            if (name.IndexOf("Renraku", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Corp", StringComparison.OrdinalIgnoreCase) >= 0) return "Corporate";
            if (name.IndexOf("LoneStar", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Knight", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Sec", StringComparison.OrdinalIgnoreCase) >= 0) return "Security";
            if (name.IndexOf("Drone", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Turret", StringComparison.OrdinalIgnoreCase) >= 0) return "Drones";
            if (name.IndexOf("Ghoul", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Infected", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("CFD", StringComparison.OrdinalIgnoreCase) >= 0) return "Infected";
            if (name.IndexOf("Spirit", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Mage", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Shaman", StringComparison.OrdinalIgnoreCase) >= 0) return "Magic";
            if (name.IndexOf("Gang", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Halloween", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Mafia", StringComparison.OrdinalIgnoreCase) >= 0) return "Syndicate & Gangs";
            return "Other";
        }

        private static bool GetBoolFromDict(IDictionary d, string key, bool defaultVal)
        {
            if (d == null || !d.Contains(key) || d[key] == null)
            {
                return defaultVal;
            }
            try
            {
                return Convert.ToBoolean(d[key]);
            }
            catch
            {
                return defaultVal;
            }
        }

        private static Dictionary<string, object> ToStringObjectDictionary(IDictionary raw)
        {
            var res = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (raw == null)
            {
                return res;
            }
            foreach (DictionaryEntry kvp in raw)
            {
                var k = kvp.Key as string;
                if (!string.IsNullOrEmpty(k))
                {
                    res[k] = kvp.Value;
                }
            }
            return res;
        }
    }
}
