using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;
using Shadowrun.LocalService.Core.Commands;
using Shadowrun.LocalService.Core.Simulation;

namespace Shadowrun.LocalService.Core.Protocols
{
    public sealed partial class APlayTcpStub : IExtendedMissionRuntimeBridge
    {
        public const ulong ExtendedProtocolEntityId = 900UL;
        public const ushort ExtendedProtocolTypeId = 900;

        // Server -> Client Entity 900 fields (UTF-16 JSON payload)
        public const ushort ExtFieldSpectateEvent = 1;
        public const ushort ExtFieldMatchLobbyEvent = 2;
        public const ushort ExtFieldGmMissionEvent = 3;

        // Client -> Server Entity 900 fields (UTF-16 JSON payload)
        public const ushort ExtFieldClientCapabilityHello = 10;
        public const ushort ExtFieldGmMissionCommand = 11;
        public const ushort ExtFieldSpectateControl = 12;

        private static readonly JavaScriptSerializer ExtJson = CreateExtSerializer();

        private static JavaScriptSerializer CreateExtSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = 16 * 1024 * 1024;
            return s;
        }

        private sealed class ActiveAPlayPeerSession
        {
            public readonly object ExtSendSync = new object();
            public string Peer;
            public NetworkStream Stream;
            public Guid AccountId;
            public string IdentityHash;
            public int CareerIndex;
            public string CharacterName;
            public ulong GameClientEntityId;
            public bool IsBostonRecompiledPeer;
            public bool HasExtEntityIntroduced;
            public bool HasMissionEntitiesIntroduced;
            public long NextExtMsgNo;
        }

        private sealed class PendingMissionAttachment
        {
            public string CoopGroupName;
            public string MapName;
            public ServerSimulationSession Simulation;
            public object SyncRoot;
        }

        private readonly object _extPeersLock = new object();
        private readonly Dictionary<string, ActiveAPlayPeerSession> _extPeersByPeer = new Dictionary<string, ActiveAPlayPeerSession>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, string> _latestPeerByAccount = new Dictionary<Guid, string>();
        private readonly Dictionary<string, PendingMissionAttachment> _pendingMissionAttachmentByPeer = new Dictionary<string, PendingMissionAttachment>(StringComparer.OrdinalIgnoreCase);

        private ServerCommandService _commandService;

        public void AttachCommandService(ServerCommandService commandService)
        {
            _commandService = commandService;
        }

        private void RegisterActiveAPlayPeer(string peer, NetworkStream stream, Guid accountId, string identityHash, ulong gameClientEntityId, string deviceModel)
        {
            if (IsNullOrWhiteSpace(peer) || stream == null || accountId == Guid.Empty)
            {
                return;
            }

            var isNewPeer = !IsNullOrWhiteSpace(deviceModel)
                && deviceModel.Trim().StartsWith("GodotWeb", StringComparison.OrdinalIgnoreCase);

            ClientCapabilityRegistry.Shared.RegisterAPlayConnect(accountId, peer, deviceModel);

            ActiveAPlayPeerSession session;
            lock (_extPeersLock)
            {
                if (!_extPeersByPeer.TryGetValue(peer, out session) || session == null)
                {
                    session = new ActiveAPlayPeerSession
                    {
                        Peer = peer,
                        NextExtMsgNo = 900000L,
                    };
                    _extPeersByPeer[peer] = session;
                }

                session.Stream = stream;
                session.AccountId = accountId;
                session.IdentityHash = identityHash;
                session.GameClientEntityId = gameClientEntityId;
                session.IsBostonRecompiledPeer = isNewPeer;
                _latestPeerByAccount[accountId] = peer;
            }

            // ONLY introduce Entity 900 to verified BostonRecompiled peers (never to legacy Unity sockets!).
            if (isNewPeer)
            {
                EnsureExtendedEntityIntroduced(peer);
            }
        }

        private void UpdateActiveAPlayPeerCareer(string peer, int careerIndex, string characterName)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            lock (_extPeersLock)
            {
                ActiveAPlayPeerSession session;
                if (_extPeersByPeer.TryGetValue(peer, out session) && session != null)
                {
                    session.CareerIndex = careerIndex;
                    session.CharacterName = characterName;
                }
            }
        }

        private void UnregisterActiveAPlayPeer(string peer, Guid accountId)
        {
            RemoveSpectatorByPeer(peer);
            HandleLobbyDisconnectForAccount(accountId);
            ClientCapabilityRegistry.Shared.UnregisterPeer(peer);

            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            lock (_extPeersLock)
            {
                _extPeersByPeer.Remove(peer);
                _pendingMissionAttachmentByPeer.Remove(peer);
                if (accountId != Guid.Empty)
                {
                    string mappedPeer;
                    if (_latestPeerByAccount.TryGetValue(accountId, out mappedPeer)
                        && string.Equals(mappedPeer, peer, StringComparison.OrdinalIgnoreCase))
                    {
                        _latestPeerByAccount.Remove(accountId);
                    }
                }
            }
        }

        private ActiveAPlayPeerSession TryGetActivePeerForAccount(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return null;
            }

            lock (_extPeersLock)
            {
                string peer;
                if (!_latestPeerByAccount.TryGetValue(accountId, out peer) || IsNullOrWhiteSpace(peer))
                {
                    return null;
                }

                ActiveAPlayPeerSession session;
                if (_extPeersByPeer.TryGetValue(peer, out session))
                {
                    return session;
                }
                return null;
            }
        }

        private void SetPendingMissionAttachment(string peer, string coopGroupName, string mapName, ServerSimulationSession sim, object syncRoot)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            lock (_extPeersLock)
            {
                _pendingMissionAttachmentByPeer[peer] = new PendingMissionAttachment
                {
                    CoopGroupName = coopGroupName,
                    MapName = mapName,
                    Simulation = sim,
                    SyncRoot = syncRoot,
                };
            }
        }

        private bool TryConsumePendingMissionAttachment(
            string peer,
            ref string currentCoopGroupName,
            ref string currentMissionMapName,
            ref ServerSimulationSession simulationSession,
            ref object simulationSessionSync)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return false;
            }

            PendingMissionAttachment att = null;
            lock (_extPeersLock)
            {
                if (_pendingMissionAttachmentByPeer.TryGetValue(peer, out att))
                {
                    _pendingMissionAttachmentByPeer.Remove(peer);
                }
            }

            if (att == null)
            {
                return false;
            }

            currentCoopGroupName = att.CoopGroupName;
            currentMissionMapName = att.MapName;
            simulationSession = att.Simulation;
            simulationSessionSync = att.SyncRoot;
            return true;
        }

        private void MarkMissionEntitiesIntroducedForPeer(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }
            lock (_extPeersLock)
            {
                ActiveAPlayPeerSession session;
                if (_extPeersByPeer.TryGetValue(peer, out session) && session != null)
                {
                    session.HasMissionEntitiesIntroduced = true;
                }
            }
        }

        private bool IsPeerBostonRecompiled(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return false;
            }
            lock (_extPeersLock)
            {
                ActiveAPlayPeerSession session;
                return _extPeersByPeer.TryGetValue(peer, out session) && session != null && session.IsBostonRecompiledPeer;
            }
        }

        private void EnsureExtendedEntityIntroduced(string peer)
        {
            ActiveAPlayPeerSession session = null;
            lock (_extPeersLock)
            {
                if (!_extPeersByPeer.TryGetValue(peer, out session) || session == null || session.Stream == null || !session.IsBostonRecompiledPeer)
                {
                    return;
                }
            }

            lock (session.ExtSendSync)
            {
                if (session.HasExtEntityIntroduced || !session.IsBostonRecompiledPeer)
                {
                    return;
                }

                var msgNo = unchecked((ulong)Interlocked.Increment(ref session.NextExtMsgNo));
                var introRaw = Concat(new byte[] { 3 }, BitConverter.GetBytes(ExtendedProtocolEntityId), BitConverter.GetBytes(ExtendedProtocolTypeId), BitConverter.GetBytes(0));
                var introCore = BuildCoreDirectSystem(1, introRaw, msgNo);
                SendRawFrame(session.Stream, session.Peer, PrefixLength(introCore), "sent AP introduce BostonRecompiledExt entity (id=900)");

                var ownerMsgNo = unchecked((ulong)Interlocked.Increment(ref session.NextExtMsgNo));
                var ownerCore = BuildCoreDirectSystem(1, BuildApSharedEntitySetOwner(ExtendedProtocolEntityId, ExtendedProtocolTypeId), ownerMsgNo);
                SendRawFrame(session.Stream, session.Peer, PrefixLength(ownerCore), "sent AP set-owner BostonRecompiledExt entity (id=900)");

                session.HasExtEntityIntroduced = true;
            }
        }

        private bool SendExtendedEventToPeer(string peer, ushort fieldId, object payloadObj, string note)
        {
            if (IsNullOrWhiteSpace(peer) || payloadObj == null)
            {
                return false;
            }

            ActiveAPlayPeerSession session = null;
            lock (_extPeersLock)
            {
                if (!_extPeersByPeer.TryGetValue(peer, out session) || session == null || session.Stream == null || !session.IsBostonRecompiledPeer)
                {
                    return false;
                }
            }

            string json;
            try
            {
                json = ExtJson.Serialize(payloadObj);
            }
            catch
            {
                return false;
            }

            var payloadBytes = BuildUtf16StringPayload(json);
            lock (session.ExtSendSync)
            {
                if (!session.IsBostonRecompiledPeer)
                {
                    return false;
                }
                if (!session.HasExtEntityIntroduced)
                {
                    var introMsgNo = unchecked((ulong)Interlocked.Increment(ref session.NextExtMsgNo));
                    var introRaw = Concat(new byte[] { 3 }, BitConverter.GetBytes(ExtendedProtocolEntityId), BitConverter.GetBytes(ExtendedProtocolTypeId), BitConverter.GetBytes(0));
                    SendRawFrame(session.Stream, session.Peer, PrefixLength(BuildCoreDirectSystem(1, introRaw, introMsgNo)), "sent AP introduce BostonRecompiledExt entity (id=900)");
                    var ownerMsgNo = unchecked((ulong)Interlocked.Increment(ref session.NextExtMsgNo));
                    SendRawFrame(session.Stream, session.Peer, PrefixLength(BuildCoreDirectSystem(1, BuildApSharedEntitySetOwner(ExtendedProtocolEntityId, ExtendedProtocolTypeId), ownerMsgNo)), "sent AP set-owner BostonRecompiledExt entity (id=900)");
                    session.HasExtEntityIntroduced = true;
                }

                var msgNo = unchecked((ulong)Interlocked.Increment(ref session.NextExtMsgNo));
                var core = BuildCoreDirectSystem(1, BuildApSharedFieldEvent(5, ExtendedProtocolEntityId, fieldId, payloadBytes), msgNo);
                return SendRawFrame(session.Stream, session.Peer, PrefixLength(core), note ?? ("sent BostonRecompiledExt field " + fieldId));
            }
        }

        private bool SendExtendedEventToAccount(Guid accountId, ushort fieldId, object payloadObj, string note)
        {
            var session = TryGetActivePeerForAccount(accountId);
            if (session == null)
            {
                return false;
            }

            return SendExtendedEventToPeer(session.Peer, fieldId, payloadObj, note);
        }

        private void HandleExtendedEntityCall(
            string peer,
            Guid activeIdentityGuid,
            ushort fieldId,
            List<string> payloadStrings)
        {
            if (activeIdentityGuid == Guid.Empty)
            {
                return;
            }

            var jsonText = (payloadStrings != null && payloadStrings.Count > 0) ? payloadStrings[0] : null;
            Dictionary<string, object> dict = null;
            if (!IsNullOrWhiteSpace(jsonText))
            {
                try
                {
                    dict = ExtJson.DeserializeObject(jsonText) as Dictionary<string, object>;
                }
                catch
                {
                    dict = null;
                }
            }

            if (fieldId == ExtFieldClientCapabilityHello)
            {
                var version = GetExtString(dict, "clientVersion") ?? "1.0";
                var caps = GetExtStringList(dict, "capabilities");
                lock (_extPeersLock)
                {
                    ActiveAPlayPeerSession ps;
                    if (_extPeersByPeer.TryGetValue(peer, out ps) && ps != null)
                    {
                        ps.IsBostonRecompiledPeer = true;
                    }
                }
                ClientCapabilityRegistry.Shared.RegisterPeerCapabilities(activeIdentityGuid, peer, version, caps);
                EnsureExtendedEntityIntroduced(peer);
                return;
            }

            // Fail closed when _commandService is unavailable or caller is not authorized (Admin gate)
            if (_commandService == null || (_commandService.RequireAdminForExtendedFeatures && !_commandService.IsAccountAdminById(activeIdentityGuid)))
            {
                return;
            }

            if (fieldId == ExtFieldSpectateControl)
            {
                var action = (GetExtString(dict, "action") ?? string.Empty).Trim().ToLowerInvariant();
                if (action == "leave")
                {
                    LeaveSpectate(activeIdentityGuid, GetExtString(dict, "sessionId"));
                }
                return;
            }

            if (fieldId == ExtFieldGmMissionCommand)
            {
                var action = GetExtString(dict, "action");
                ExecuteGmCommandInternal(activeIdentityGuid, action, dict);
            }
        }

        private static string GetExtString(IDictionary<string, object> d, string key)
        {
            if (d == null || string.IsNullOrEmpty(key))
            {
                return null;
            }
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                return Convert.ToString(v);
            }
            return null;
        }

        private static List<string> GetExtStringList(IDictionary<string, object> d, string key)
        {
            var res = new List<string>();
            if (d == null || string.IsNullOrEmpty(key))
            {
                return res;
            }
            object v;
            if (!d.TryGetValue(key, out v) || v == null)
            {
                return res;
            }
            var al = v as ArrayList;
            if (al != null)
            {
                for (var i = 0; i < al.Count; i++)
                {
                    if (al[i] != null) res.Add(Convert.ToString(al[i]));
                }
                return res;
            }
            var arr = v as object[];
            if (arr != null)
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    if (arr[i] != null) res.Add(Convert.ToString(arr[i]));
                }
            }
            return res;
        }

        private static int GetExtInt(IDictionary<string, object> d, string key, int defVal)
        {
            if (d == null || string.IsNullOrEmpty(key)) return defVal;
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v); } catch { }
            }
            return defVal;
        }

        private static ulong GetExtULong(IDictionary<string, object> d, string key, ulong defVal)
        {
            if (d == null || string.IsNullOrEmpty(key)) return defVal;
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToUInt64(v); } catch { }
            }
            return defVal;
        }

        private static bool GetExtBool(IDictionary<string, object> d, string key, bool defVal)
        {
            if (d == null || string.IsNullOrEmpty(key)) return defVal;
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { }
            }
            return defVal;
        }
    }
}
