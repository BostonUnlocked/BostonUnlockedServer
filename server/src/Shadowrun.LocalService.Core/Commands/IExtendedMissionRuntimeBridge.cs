using System;
using System.Collections.Generic;

namespace Shadowrun.LocalService.Core.Commands
{
    public interface IExtendedMissionRuntimeBridge
    {
        // Spectator Mode (Phase 1)
        Dictionary<string, object> GetSpectateTargets(Guid callerAccountId, bool includeNonFriendsForAdmin);
        Dictionary<string, object> JoinSpectate(Guid callerAccountId, Guid targetAccountId, string sessionId);
        Dictionary<string, object> LeaveSpectate(Guid callerAccountId, string sessionId);

        // 5-Slot (4v1) Extended Match Lobbies (Phase 2 & 3 & 4)
        Dictionary<string, object> GetMatchLobbies(Guid callerAccountId);
        Dictionary<string, object> CreateMatchLobby(Guid hostAccountId, string mode, string mapName, bool importParty, IDictionary<string, object> rules);
        Dictionary<string, object> InviteToMatchLobby(Guid callerAccountId, string lobbyId, Guid targetAccountId, string role);
        Dictionary<string, object> RespondToMatchLobby(Guid callerAccountId, string lobbyId, bool accept);
        Dictionary<string, object> UpdateMatchLobby(Guid callerAccountId, string lobbyId, string mapName, IDictionary<string, object> rules, Guid assignAccountId, string assignRole);
        Dictionary<string, object> SetMatchLobbyReady(Guid callerAccountId, string lobbyId, bool ready);
        Dictionary<string, object> LeaveMatchLobby(Guid callerAccountId, string lobbyId);
        Dictionary<string, object> LaunchMatchLobby(Guid callerAccountId, string lobbyId);

        // Game Master Mode HTTP fallback / catalog (Phase 3)
        Dictionary<string, object> ExecuteGmCommandFromHttp(Guid callerAccountId, string action, IDictionary<string, object> payload);
    }
}
