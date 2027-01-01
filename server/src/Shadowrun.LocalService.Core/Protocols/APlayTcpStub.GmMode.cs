using System;
using System.Collections.Generic;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub
    {
        public Dictionary<string, object> ExecuteGmCommandFromHttp(Guid callerAccountId, string action, IDictionary<string, object> payload)
        {
            return ExecuteGmCommandInternal(callerAccountId, action, payload);
        }

        private Dictionary<string, object> ExecuteGmCommandInternal(Guid callerAccountId, string action, IDictionary<string, object> payload)
        {
            var act = (action ?? string.Empty).Trim().ToLowerInvariant();
            if (IsNullOrWhiteSpace(act))
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "MissingAction" }, { "message", "GM action is required." } };
            }

            CoopMissionSessionState session = null;
            CoopMissionParticipant[] participants = null;
            lock (_coopMissionLock)
            {
                foreach (var kvp in _coopMissionSessions)
                {
                    var s = kvp.Value;
                    if (s != null && s.GmAccountId == callerAccountId && s.Simulation != null)
                    {
                        session = s;
                        List<CoopMissionParticipant> plist;
                        if (_coopMissionParticipants.TryGetValue(kvp.Key, out plist) && plist != null)
                        {
                            participants = plist.ToArray();
                        }
                        break;
                    }
                }
            }

            if (session == null || session.Simulation == null)
            {
                return new Dictionary<string, object> { { "ok", false }, { "code", "NoActiveGmMission" }, { "message", "No active Game Master mission found for your account." } };
            }

            Dictionary<string, object> eventPayload = null;
            IList<ServerSimulationSession.AiTurnAction> followUpAiActions = null;
            string error = null;
            bool ok = false;

            lock (session.SyncRoot)
            {
                if (act == "spawn_actor")
                {
                    var templateId = GetExtULong(payload, "templateId", 0UL);
                    var teamId = GetExtInt(payload, "teamId", 2);
                    var x = GetExtInt(payload, "x", 0);
                    var y = GetExtInt(payload, "y", 0);
                    var aiControlled = GetExtBool(payload, "aiControlled", false);
                    var hpOverride = GetExtInt(payload, "hpOverride", 0);
                    var displayName = GetExtString(payload, "displayName") ?? string.Empty;

                    int spawnedId;
                    int actualX;
                    int actualY;
                    uint[] postSeeds;
                    ok = session.Simulation.ExecuteGmSpawnActor(templateId, teamId, x, y, aiControlled, hpOverride, out spawnedId, out actualX, out actualY, out postSeeds, out error);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "entityId", spawnedId },
                            { "templateId", templateId.ToString() },
                            { "teamId", teamId },
                            { "x", actualX },
                            { "y", actualY },
                            { "aiControlled", aiControlled },
                            { "hpOverride", hpOverride },
                            { "displayName", displayName },
                            { "seeds", postSeeds ?? new uint[4] },
                        };
                    }
                }
                else if (act == "despawn_actor")
                {
                    var entityId = GetExtInt(payload, "entityId", 0);
                    var killMode = GetExtBool(payload, "kill", false);
                    ok = session.Simulation.ExecuteGmDespawnActor(entityId, killMode, out error);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "entityId", entityId },
                            { "kill", killMode },
                        };
                    }
                }
                else if (act == "modify_actor")
                {
                    var entityId = GetExtInt(payload, "entityId", 0);
                    var hpDelta = GetExtInt(payload, "hpDelta", 0);
                    var apDelta = GetExtInt(payload, "apDelta", 0);
                    var newTeamId = GetExtInt(payload, "teamId", -1);
                    ok = session.Simulation.ExecuteGmModifyActor(entityId, hpDelta, apDelta, newTeamId, out error);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "entityId", entityId },
                            { "hpDelta", hpDelta },
                            { "apDelta", apDelta },
                            { "teamId", newTeamId },
                        };
                    }
                }
                else if (act == "set_control_mode")
                {
                    var entityId = GetExtInt(payload, "entityId", 0);
                    var teamId = GetExtInt(payload, "teamId", -1);
                    var aiControlled = GetExtBool(payload, "aiControlled", false);
                    ok = session.Simulation.ExecuteGmSetControlMode(entityId, teamId, aiControlled, out error);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "entityId", entityId },
                            { "teamId", teamId },
                            { "aiControlled", aiControlled },
                        };
                        if (aiControlled && session.Simulation.IsCurrentTeamAiControlled())
                        {
                            followUpAiActions = session.Simulation.SkipAiTurnsIfNeeded();
                        }
                    }
                }
                else if (act == "toggle_door")
                {
                    var doorId = GetExtString(payload, "doorId") ?? string.Empty;
                    var open = GetExtBool(payload, "open", true);
                    ok = session.Simulation.ExecuteGmToggleDoor(doorId, open, out error);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "doorId", doorId },
                            { "open", open },
                        };
                    }
                }
                else if (act == "narration")
                {
                    var speaker = GetExtString(payload, "speaker") ?? "GAME MASTER";
                    var text = GetExtString(payload, "text") ?? string.Empty;
                    var style = GetExtString(payload, "style") ?? "comms";
                    if (text.Length > 500) text = text.Substring(0, 500);
                    if (speaker.Length > 60) speaker = speaker.Substring(0, 60);
                    ok = !IsNullOrWhiteSpace(text);
                    if (ok)
                    {
                        eventPayload = new Dictionary<string, object>
                        {
                            { "speaker", speaker },
                            { "text", text },
                            { "style", style },
                        };
                    }
                    else
                    {
                        error = "Narration text is required.";
                    }
                }
                else if (act == "set_pause")
                {
                    var paused = GetExtBool(payload, "paused", false);
                    session.Simulation.IsPausedByGm = paused;
                    ok = true;
                    eventPayload = new Dictionary<string, object>
                    {
                        { "paused", paused },
                    };
                    if (!paused && session.Simulation.IsCurrentTeamAiControlled())
                    {
                        followUpAiActions = session.Simulation.SkipAiTurnsIfNeeded();
                    }
                }
                else if (act == "end_mission")
                {
                    var outcome = GetExtString(payload, "outcome") ?? "Victory";
                    session.Simulation.Stop();
                    ok = true;
                    eventPayload = new Dictionary<string, object>
                    {
                        { "outcome", outcome },
                    };
                }
                else
                {
                    error = "Unsupported GM action: " + act;
                }
            }

            if (!ok)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "code", "GmCommandFailed" },
                    { "message", error ?? "GM command failed." },
                };
            }

            var envelope = new Dictionary<string, object>
            {
                { "sessionId", session.MissionInstanceId ?? session.CoopGroupName },
                { "action", act },
                { "payload", eventPayload ?? new Dictionary<string, object>() },
            };

            if (participants != null)
            {
                for (var i = 0; i < participants.Length; i++)
                {
                    if (participants[i] != null)
                    {
                        SendExtendedEventToPeer(participants[i].Peer, ExtFieldGmMissionEvent, envelope, "sent GM event (" + act + ")");
                    }
                }
            }

            RecordAndFanoutGmEvent(null, session.CoopGroupName, act, eventPayload);

            // If switching control mode to AI or unpausing triggered immediate AI turns, broadcast them!
            if (followUpAiActions != null && followUpAiActions.Count > 0)
            {
                var aiMsgBase = ReserveMetaGameplayMsgNos(followUpAiActions.Count + 4);
                TryBroadcastAiTurnActions(null, null, session.CoopGroupName, 5UL, aiMsgBase, followUpAiActions, session.Simulation);
            }

            if (act == "end_mission")
            {
                if (!IsNullOrWhiteSpace(session.ExtendedLobbyId))
                {
                    ResetExtendedLobbyAfterMission(session.ExtendedLobbyId);
                }
                CloseSpectatableMission(null, session.CoopGroupName);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "action", act },
                { "payload", eventPayload },
            };
        }
    }
}
