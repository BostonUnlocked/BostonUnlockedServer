using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using PhotonProxy.ChatAndFriends.Client.DTOs;
using PhotonProxy.Common.ServiceCommunication;
using Shadowrun.LocalService.Core.Commands;
using Shadowrun.LocalService.Core.Persistence;

namespace Shadowrun.LocalService.Core.Protocols
{
public sealed partial class PhotonProxyTcpStub : ISocialRuntimeBridge
{
    private readonly LocalServiceOptions _options;
    private readonly RequestLogger _logger;
    private readonly LocalUserStore _userStore;
    private readonly ISessionIdentityMap _sessionIdentityMap;

    private readonly FriendsStore _friendsStore;
    private readonly ChatAndFriendsState _chatAndFriends;
    private readonly HashSet<Guid> _chatAdminAccountIds;
    private readonly bool _chatAdminOpenMode;
    private readonly Dictionary<string, IChatCommand> _chatCommands;
    private readonly CharacterStatePushBroker _characterStatePushBroker;
    private readonly HubPresenceRegistry _hubPresenceRegistry;
    private readonly AccountConnectionTerminator _accountConnectionTerminator;
    private readonly ServerCommandService _commandService;

    private readonly ClientSerializer _serializer = new ClientSerializer();
    private static readonly long AuthenticationTimeoutTicks = 10 * Stopwatch.Frequency;

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore)
        : this(options, logger, userStore, null, null, null)
    {
    }

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore, ISessionIdentityMap sessionIdentityMap)
        : this(options, logger, userStore, sessionIdentityMap, null, null)
    {
    }

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore, ISessionIdentityMap sessionIdentityMap, CharacterStatePushBroker characterStatePushBroker)
        : this(options, logger, userStore, sessionIdentityMap, characterStatePushBroker, null)
    {
    }

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore, ISessionIdentityMap sessionIdentityMap, CharacterStatePushBroker characterStatePushBroker, HubPresenceRegistry hubPresenceRegistry)
        : this(options, logger, userStore, sessionIdentityMap, characterStatePushBroker, hubPresenceRegistry, null)
    {
    }

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore, ISessionIdentityMap sessionIdentityMap, CharacterStatePushBroker characterStatePushBroker, HubPresenceRegistry hubPresenceRegistry, AccountConnectionTerminator accountConnectionTerminator)
        : this(options, logger, userStore, sessionIdentityMap, characterStatePushBroker, hubPresenceRegistry, accountConnectionTerminator, null)
    {
    }

    public PhotonProxyTcpStub(LocalServiceOptions options, RequestLogger logger, LocalUserStore userStore, ISessionIdentityMap sessionIdentityMap, CharacterStatePushBroker characterStatePushBroker, HubPresenceRegistry hubPresenceRegistry, AccountConnectionTerminator accountConnectionTerminator, ServerCommandService commandService)
    {
        _options = options;
        _logger = logger;
        _userStore = userStore;
        _sessionIdentityMap = sessionIdentityMap;
        _characterStatePushBroker = characterStatePushBroker ?? CharacterStatePushBroker.Shared;
        _hubPresenceRegistry = hubPresenceRegistry ?? new HubPresenceRegistry();
        _accountConnectionTerminator = accountConnectionTerminator;

        _friendsStore = new FriendsStore(options, logger);
        _chatAndFriends = new ChatAndFriendsState(this);
        AccountTransportLivenessRegistry.RegisterHardOfflineObserver(HandleAccountHardOffline);
        PartyHubFollowRegistry.SetGroupMembershipValidator(_chatAndFriends.AreAccountsInSamePartyWithHost);
        _chatAdminAccountIds = CheatAuthorizationPolicy.LoadChatAdminAccountIds(options, LogAdminEvent);
        _chatAdminOpenMode = CheatAuthorizationPolicy.ResolveAdminOpenMode(_chatAdminAccountIds);
        _chatCommands = BuildChatCommandMap();
        _commandService = commandService ?? new ServerCommandService(
            _options,
            _logger,
            _userStore,
            _sessionIdentityMap,
            _characterStatePushBroker,
            _hubPresenceRegistry,
            _accountConnectionTerminator);
        _commandService.AttachSocialRuntime(this);
        if (_userStore != null)
        {
            _userStore.PlayerInfoChanged += NotifyPlayerInfoChanged;
        }
    }

    public bool IsAccountOnline(Guid accountId)
    {
        return _chatAndFriends != null && _chatAndFriends.IsAccountOnline(accountId);
    }

    public int GetOnlineAccountCount()
    {
        return _chatAndFriends != null ? _chatAndFriends.GetOnlineAccountCount() : 0;
    }

    public Guid[] GetOnlineAccountIds()
    {
        return _chatAndFriends != null ? (_chatAndFriends.GetOnlineAccountIds() ?? new Guid[0]) : new Guid[0];
    }

    public Guid[] GetGroupMemberAccountIds(Guid accountId)
    {
        return _chatAndFriends != null ? (_chatAndFriends.GetGroupMemberAccountIds(accountId) ?? new Guid[0]) : new Guid[0];
    }

    public bool AreFriends(Guid accountIdA, Guid accountIdB)
    {
        if (accountIdA == Guid.Empty || accountIdB == Guid.Empty || _friendsStore == null)
        {
            return false;
        }
        if (accountIdA == accountIdB)
        {
            return true;
        }
        var friends = _friendsStore.GetFriends(accountIdA);
        if (friends == null)
        {
            return false;
        }
        for (var i = 0; i < friends.Count; i++)
        {
            if (friends[i] == accountIdB)
            {
                return true;
            }
        }
        return false;
    }

    public Guid[] GetFriendAccountIds(Guid accountId)
    {
        if (accountId == Guid.Empty || _friendsStore == null)
        {
            return new Guid[0];
        }
        var friends = _friendsStore.GetFriends(accountId);
        return friends != null ? friends.ToArray() : new Guid[0];
    }

    public int BroadcastAnnouncement(Guid senderAccountId, string formattedMessage)
    {
        return _chatAndFriends != null ? _chatAndFriends.BroadcastAnnouncement(senderAccountId, formattedMessage) : 0;
    }

    public int BroadcastGlobalMessage(string category, string messageId, string title, string message)
    {
        return _chatAndFriends != null ? _chatAndFriends.BroadcastGlobalMessage(category, messageId, title, message) : 0;
    }

    private void NotifyPlayerInfoChanged(Guid accountId)
    {
        _chatAndFriends.QueuePlayerInfoChanged(accountId);
    }

    private void HandleAccountHardOffline(Guid accountId)
    {
        if (accountId == Guid.Empty || _chatAndFriends == null)
        {
            return;
        }

        _chatAndFriends.HandleHardOfflineAccount(accountId);
    }

    public void Run(ManualResetEvent stopEvent)
    {
        var listener = new TcpListener(ResolveBindAddress(_options.Host), _options.PhotonPort);
        listener.Start();
        _logger.Log(new
        {
            ts = RequestLogger.UtcNowIso(),
            type = "photon",
            message = string.Format("tcp stub listening on {0}:{1}", _options.Host, _options.PhotonPort),
        });

        ThreadPool.QueueUserWorkItem(delegate
        {
            stopEvent.WaitOne();
            try { listener.Stop(); }
            catch { }
        });

        try
        {
            while (!stopEvent.WaitOne(0))
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    if (stopEvent.WaitOne(0))
                    {
                        break;
                    }
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                var acceptedAt = Stopwatch.GetTimestamp();
                ThreadPool.QueueUserWorkItem(delegate (object state)
                {
                    HandleClient((TcpClient)state, stopEvent, acceptedAt);
                }, client);
            }
        }
        finally
        {
            listener.Stop();
            PartyHubFollowRegistry.ClearGroupMembershipValidator(_chatAndFriends.AreAccountsInSamePartyWithHost);
            if (_userStore != null) _userStore.PlayerInfoChanged -= NotifyPlayerInfoChanged;
        }
    }

    private void HandleClient(TcpClient client, ManualResetEvent stopEvent, long acceptedAt)
    {
        using (client)
        {
            var endpoint = client.Client.RemoteEndPoint != null ? client.Client.RemoteEndPoint.ToString() : "unknown";
            var connectionHash = RequestLogger.CreateConnectionHash("photon", endpoint);
            _logger.RegisterConnectionContext("photon", endpoint, connectionHash);
            ConnectionState state = null;
            try
            {
                client.ReceiveTimeout = 2000;
                client.SendTimeout = 2000;
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "photon-conn",
                    connectionHash = connectionHash,
                    peer = endpoint,
                    note = "connected",
                });

                using (var stream = client.GetStream())
                {
                    var recvBuffer = new List<byte>();
                    var initCallbackSent = false;

                    state = new ConnectionState
                    {
                        ConnectionId = Guid.NewGuid(),
                        ConnectionHash = connectionHash,
                        Endpoint = endpoint,
                        Client = client,
                        Stream = stream,
                    };

                    while (!stopEvent.WaitOne(0))
                    {
                        var chunk = ReadChunk(stream, endpoint, stopEvent, state, acceptedAt);
                        if (chunk.Length <= 0)
                        {
                            break;
                        }

                        _logger.LogLow(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "photon-chunk",
                            connectionHash = connectionHash,
                            peer = endpoint,
                            bytes = chunk.Length,
                            hexPreview = ToHexString(chunk, 0, Math.Min(128, chunk.Length)).ToLowerInvariant(),
                            asciiPreview = Encoding.ASCII.GetString(chunk, 0, Math.Min(160, chunk.Length)),
                        });

                        recvBuffer.AddRange(chunk);

                        while (recvBuffer.Count > 0)
                        {
                            if (AuthenticationExpired(state, endpoint, acceptedAt)) return;
                            if (recvBuffer[0] == 0xF0)
                            {
                                if (recvBuffer.Count < 5)
                                {
                                    break;
                                }

                                var pingRequest = recvBuffer.Take(5).ToArray();
                                recvBuffer.RemoveRange(0, 5);

                                var ticks = (uint)(GetUnixTimeMilliseconds() & 0xFFFFFFFF);
                                var pingResponse = new byte[9];
                                pingResponse[0] = 0xF0;
                                pingResponse[1] = (byte)(ticks >> 24);
                                pingResponse[2] = (byte)(ticks >> 16);
                                pingResponse[3] = (byte)(ticks >> 8);
                                pingResponse[4] = (byte)ticks;
                                Buffer.BlockCopy(pingRequest, 1, pingResponse, 5, 4);

                                if (!SendRaw(stream, endpoint, pingResponse, "ping-response"))
                                {
                                    return;
                                }
                                continue;
                            }

                            if (recvBuffer.Count < 7)
                            {
                                break;
                            }

                            if (recvBuffer[0] != 0xFB)
                            {
                                _logger.Log(new
                                {
                                    ts = RequestLogger.UtcNowIso(),
                                    type = "photon-parse",
                                    connectionHash = connectionHash,
                                    peer = endpoint,
                                    note = "unexpected-leading-byte",
                                    b = recvBuffer[0],
                                });
                                recvBuffer.RemoveAt(0);
                                continue;
                            }

                            var frameLen = (recvBuffer[1] << 24)
                                | (recvBuffer[2] << 16)
                                | (recvBuffer[3] << 8)
                                | recvBuffer[4];

                            if (frameLen < 7)
                            {
                                _logger.Log(new
                                {
                                    ts = RequestLogger.UtcNowIso(),
                                    type = "photon-parse",
                                    connectionHash = connectionHash,
                                    peer = endpoint,
                                    note = "invalid-frame-length",
                                    frameLen,
                                });
                                recvBuffer.RemoveAt(0);
                                continue;
                            }

                            if (recvBuffer.Count < frameLen)
                            {
                                break;
                            }

                            var frame = recvBuffer.Take(frameLen).ToArray();
                            recvBuffer.RemoveRange(0, frameLen);

                            var channel = frame[5];
                            var reliable = frame[6];
                            var payload = new byte[frame.Length - 7];
                            Buffer.BlockCopy(frame, 7, payload, 0, payload.Length);

                        _logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "photon-frame",
                            connectionHash = connectionHash,
                            peer = endpoint,
                            frameLen,
                            channel,
                            reliable,
                            payloadLen = payload.Length,
                            payloadHex = ToHexString(payload, 0, Math.Min(128, payload.Length)).ToLowerInvariant(),
                        });

                        if (payload.Length >= 2 && payload[0] == 0xF3)
                        {
                            _logger.Log(new
                            {
                                ts = RequestLogger.UtcNowIso(),
                                type = "photon-command",
                                connectionHash = connectionHash,
                                peer = endpoint,
                                command = payload[1],
                                payloadLen = payload.Length,
                            });
                        }

                        if (!initCallbackSent && payload.Length >= 2 && payload[0] == 0xF3 && payload[1] == 0x00)
                        {
                            if (!SendPhotonFrame(stream, endpoint, new byte[] { 0xF3, 0x01 }, "init-callback"))
                            {
                                return;
                            }
                            initCallbackSent = true;
                        }

                        if (payload.Length >= 3 && payload[0] == 0xF3 && payload[1] == 0x02)
                        {
                            var opCode = payload[2];

                            byte[] operationResponsePayload;
                            if (opCode == 0x64)
                            {
                                var envelope = ParseServiceEnvelopeRequest(payload);
                                var operationId = envelope != null ? envelope.OperationId : 1;
                                var operationName = envelope != null ? envelope.OperationName : null;

                                byte[] serviceResponseBytes;
                                try
                                {
                                    serviceResponseBytes = BuildSerializedServiceResponse(state, operationId, operationName, envelope != null ? envelope.RequestPayload : null);
                                }
                                catch (Exception ex)
                                {
                                    _logger.Log(new
                                    {
                                        ts = RequestLogger.UtcNowIso(),
                                        type = "photon-op64-error",
                                        peer = endpoint,
                                        operationId,
                                        operationName,
                                        message = ex.Message,
                                    });

                                    serviceResponseBytes = BuildSerializedErrorServiceResponse(operationId, "Unhandled PhotonProxy operation: " + operationName);
                                }

                                operationResponsePayload = BuildOperationResponseWithSingleByteArrayParam(opCode, 100, serviceResponseBytes);

                                _logger.Log(new
                                {
                                    ts = RequestLogger.UtcNowIso(),
                                    type = "photon-op64-response",
                                    peer = endpoint,
                                    operationId,
                                    operationName,
                                    responsePayloadLen = serviceResponseBytes != null ? serviceResponseBytes.Length : 0,
                                    responsePayloadHex = serviceResponseBytes != null ? ToHexString(serviceResponseBytes, 0, Math.Min(128, serviceResponseBytes.Length)).ToLowerInvariant() : string.Empty,
                                });
                            }
                            else
                            {
                                TryBindAccountFromLegacyAuthOperation(state, payload, opCode);

                                operationResponsePayload = new byte[]
                                {
                                    0xF3,
                                    0x03,
                                    opCode,
                                    0x00,
                                    0x00,
                                    0x2A,
                                    0x00,
                                    0x00,
                                };
                            }

                            if (!SendPhotonFrame(stream, endpoint, operationResponsePayload, string.Format("op-response-{0:x2}", opCode)))
                            {
                                return;
                            }

                            if (state != null && state.RequestedDisconnect)
                            {
                                return;
                            }
                        }
                    }
                }
            }
            }
            finally
            {
                // Best-effort: unregister this peer from shared state.
                try
                {
                    if (state != null && state.AccountId != Guid.Empty)
                    {
                        AccountTransportLivenessRegistry.MarkDisconnected(state.AccountId, AccountTransportLivenessRegistry.TransportPhoton);

                        var snapshot = AccountTransportLivenessRegistry.Evaluate(state.AccountId);
                        _logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "transport-disconnected",
                            protocol = "photon",
                            accountId = state.AccountId,
                            connectionHash = state.ConnectionHash,
                            peer = state.Endpoint,
                            photonConnections = snapshot.PhotonConnections,
                            aplayConnections = snapshot.APlayConnections,
                        });
                        _logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = "account-liveness-evaluated",
                            protocol = "photon",
                            accountId = state.AccountId,
                            isSocialOnline = snapshot.IsSocialOnline,
                            isHardOffline = snapshot.IsHardOffline,
                            photonConnections = snapshot.PhotonConnections,
                            aplayConnections = snapshot.APlayConnections,
                            reason = "disconnect",
                        });
                    }

                    if (state != null)
                    {
                        _chatAndFriends.Unregister(state.ConnectionId);
                    }
                }
                catch
                {
                }

                // If this disconnect caused the account to go offline (no remaining Photon connections), notify friends.
                try
                {
                    var shouldNotifyOffline = state != null
                        && state.AccountId != Guid.Empty
                        && !AccountTransportLivenessRegistry.IsOnline(state.AccountId)
                        && (_chatAndFriends == null || !_chatAndFriends.IsAccountOnline(state.AccountId));

                    if (state != null && state.AccountId != Guid.Empty)
                    {
                        _logger.Log(new
                        {
                            ts = RequestLogger.UtcNowIso(),
                            type = shouldNotifyOffline ? "group-offline-action-applied" : "group-offline-action-skipped",
                            protocol = "photon",
                            accountId = state.AccountId,
                            connectionHash = state.ConnectionHash,
                            peer = state.Endpoint,
                            reason = shouldNotifyOffline ? "social-offline-transition" : "account-still-online-or-social-state-active",
                        });
                    }

                    if (shouldNotifyOffline)
                    {
                        NotifyFriendsPresenceChanged(state.AccountId, false);
                    }
                }
                catch
                {
                }

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "photon-conn",
                    peer = endpoint,
                    note = "closed",
                });
                if (_accountConnectionTerminator != null)
                {
                    _accountConnectionTerminator.Unregister("photon", connectionHash);
                }

                _logger.ClearConnectionContext("photon", endpoint, connectionHash);
            }
        }
    }

    private void NotifyFriendsPresenceChanged(Guid accountId, bool isOnline)
    {
        if (accountId == Guid.Empty || _friendsStore == null || _chatAndFriends == null)
        {
            return;
        }

        try
        {
            var friendIds = _friendsStore.GetFriends(accountId);
            for (var i = 0; i < friendIds.Count; i++)
            {
                var friendId = friendIds[i];
                if (friendId == Guid.Empty || friendId == accountId)
                {
                    continue;
                }
                _chatAndFriends.PushFriendChanged(friendId, accountId, isOnline);
            }
        }
        catch
        {
        }
    }

    private bool SendPhotonFrame(NetworkStream stream, string endpoint, byte[] payload, string kind)
    {
        var frame = new byte[7 + payload.Length];
        frame[0] = 0xFB;
        frame[1] = (byte)(frame.Length >> 24);
        frame[2] = (byte)(frame.Length >> 16);
        frame[3] = (byte)(frame.Length >> 8);
        frame[4] = (byte)frame.Length;
        frame[5] = 0x00;
        frame[6] = 0x00;
        Buffer.BlockCopy(payload, 0, frame, 7, payload.Length);

        return SendRaw(stream, endpoint, frame, kind);
    }

    private bool SendRaw(NetworkStream stream, string endpoint, byte[] data, string kind)
    {
        try
        {
            var lockTaken = false;
            try
            {
                if (string.Equals(kind, "profile-invalidation", StringComparison.Ordinal))
                {
                    lockTaken = Monitor.TryEnter(stream, 2000);
                    if (!lockTaken) throw new TimeoutException("Profile invalidation timed out waiting for the Photon writer.");
                }
                else
                {
                    Monitor.Enter(stream);
                    lockTaken = true;
                }
                stream.Write(data, 0, data.Length);
            }
            finally
            {
                if (lockTaken) Monitor.Exit(stream);
            }
            Action<object> log = string.Equals(kind, "ping-response", StringComparison.Ordinal) ? (Action<object>)_logger.LogLow : _logger.Log;

            log(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "photon-frame-sent",
                peer = endpoint,
                kind,
                bytes = data.Length,
                hex = ToHexString(data, 0, data.Length).ToLowerInvariant(),
            });
            return true;
        }
        catch (Exception ex)
        {
            _logger.Log(new
            {
                ts = RequestLogger.UtcNowIso(),
                type = "photon-error",
                peer = endpoint,
                kind = string.Format("{0}-failed", kind),
                message = ex.Message,
            });
            return false;
        }
    }

    private bool AuthenticationExpired(ConnectionState state, string endpoint, long acceptedAt)
    {
        if (state.AccountId != Guid.Empty || Stopwatch.GetTimestamp() - acceptedAt < AuthenticationTimeoutTicks) return false;
        _logger.Log(new
        {
            ts = RequestLogger.UtcNowIso(),
            type = "photon-error",
            peer = endpoint,
            kind = "authentication-timeout",
        });
        return true;
    }

    private byte[] ReadChunk(NetworkStream stream, string endpoint, ManualResetEvent stopEvent, ConnectionState state, long acceptedAt)
    {
        var buffer = new byte[8192];
        while (!stopEvent.WaitOne(0))
        {
            if (AuthenticationExpired(state, endpoint, acceptedAt)) return new byte[0];
            try
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    return new byte[0];
                }
                if (read == buffer.Length)
                {
                    return buffer;
                }
                var slice = new byte[read];
                Buffer.BlockCopy(buffer, 0, slice, 0, read);
                return slice;
            }
            catch (IOException ex)
            {
                var socketError = ex.InnerException as SocketException;
                if (socketError != null && socketError.SocketErrorCode == SocketError.TimedOut)
                {
                    // ReceiveTimeout bounds shutdown latency, not the lifetime of an idle Photon session.
                    continue;
                }

                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "photon-error",
                    peer = endpoint,
                    kind = "receive-failed",
                    message = ex.Message,
                });
                return new byte[0];
            }
            catch (ObjectDisposedException ex)
            {
                _logger.Log(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "photon-error",
                    peer = endpoint,
                    kind = "receive-closed",
                    message = ex.Message,
                });
                return new byte[0];
            }
        }
        return new byte[0];
    }

    private static long GetUnixTimeMilliseconds()
    {
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return (long)(DateTime.UtcNow - epoch).TotalMilliseconds;
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (string.IsNullOrEmpty(host) || host == "0.0.0.0" || host == "+")
        {
            return IPAddress.Any;
        }
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }
        IPAddress ip;
        if (IPAddress.TryParse(host, out ip))
        {
            return ip;
        }
        return IPAddress.Any;
    }

    private static byte[] HexToBytes(string hex)
    {
        if (hex == null)
        {
            return new byte[0];
        }
        hex = hex.Trim();
        if (hex.Length % 2 != 0)
        {
            throw new ArgumentException("hex must have even length");
        }
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((FromHexNibble(hex[i * 2]) << 4) | FromHexNibble(hex[i * 2 + 1]));
        }
        return bytes;
    }

    private static int FromHexNibble(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
        if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
        throw new ArgumentException("invalid hex char");
    }

    private static string ToHexString(byte[] bytes, int offset, int count)
    {
        if (bytes == null)
        {
            return string.Empty;
        }
        var sb = new StringBuilder(count * 2);
        for (var i = 0; i < count; i++)
        {
            var b = bytes[offset + i];
            sb.Append(b.ToString("x2"));
        }
        return sb.ToString();
    }
}

[Flags]
public enum CharacterStatePushPaths
{
    None = 0,
    Wallet = 1,
    Inventory = 2,
    MetaSnapshot = 4,
    CareerSummaries = 8,
}

public sealed class CharacterStatePushBroker
{
    public static readonly CharacterStatePushBroker Shared = new CharacterStatePushBroker();

    private sealed class PendingPushEntry
    {
        public CharacterStatePushPaths UnscopedPaths;
        public Dictionary<int, CharacterStatePushPaths> PathsByCareer;
    }

    private readonly object _lock = new object();
    private readonly Dictionary<Guid, PendingPushEntry> _pendingByIdentity = new Dictionary<Guid, PendingPushEntry>();

    public void Enqueue(Guid identityGuid, CharacterStatePushPaths paths)
    {
        if (identityGuid == Guid.Empty || paths == CharacterStatePushPaths.None)
        {
            return;
        }

        lock (_lock)
        {
            PendingPushEntry entry;
            if (!_pendingByIdentity.TryGetValue(identityGuid, out entry) || entry == null)
            {
                entry = new PendingPushEntry();
                _pendingByIdentity[identityGuid] = entry;
            }
            entry.UnscopedPaths |= paths;
        }
    }

    public void EnqueueForCareer(Guid identityGuid, int careerIndex, CharacterStatePushPaths paths)
    {
        if (identityGuid == Guid.Empty || paths == CharacterStatePushPaths.None)
        {
            return;
        }

        if (careerIndex < 0)
        {
            Enqueue(identityGuid, paths);
            return;
        }

        lock (_lock)
        {
            PendingPushEntry entry;
            if (!_pendingByIdentity.TryGetValue(identityGuid, out entry) || entry == null)
            {
                entry = new PendingPushEntry();
                _pendingByIdentity[identityGuid] = entry;
            }

            if (entry.PathsByCareer == null)
            {
                entry.PathsByCareer = new Dictionary<int, CharacterStatePushPaths>();
            }

            CharacterStatePushPaths existing;
            if (entry.PathsByCareer.TryGetValue(careerIndex, out existing))
            {
                entry.PathsByCareer[careerIndex] = existing | paths;
            }
            else
            {
                entry.PathsByCareer[careerIndex] = paths;
            }
        }
    }

    public bool TryDequeue(Guid identityGuid, out CharacterStatePushPaths paths)
    {
        return TryDequeue(identityGuid, -1, out paths);
    }

    public bool TryDequeue(Guid identityGuid, int activeCareerIndex, out CharacterStatePushPaths paths)
    {
        paths = CharacterStatePushPaths.None;
        if (identityGuid == Guid.Empty)
        {
            return false;
        }

        lock (_lock)
        {
            PendingPushEntry entry;
            if (!_pendingByIdentity.TryGetValue(identityGuid, out entry) || entry == null)
            {
                return false;
            }

            _pendingByIdentity.Remove(identityGuid);

            var resolved = entry.UnscopedPaths;
            if (entry.PathsByCareer != null)
            {
                foreach (var kvp in entry.PathsByCareer)
                {
                    if (activeCareerIndex < 0 || kvp.Key == activeCareerIndex)
                    {
                        resolved |= kvp.Value;
                    }
                    else if (kvp.Value != CharacterStatePushPaths.None)
                    {
                        // Target switched active career before flush: only refresh CareerSummaries.
                        resolved |= CharacterStatePushPaths.CareerSummaries;
                    }
                }
            }

            paths = resolved;
            return paths != CharacterStatePushPaths.None;
        }
    }
}
}
