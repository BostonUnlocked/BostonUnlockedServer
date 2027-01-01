using System;
using System.Collections.Generic;

namespace Shadowrun.LocalService.Core.Protocols
{
    public enum ClientKind
    {
        Legacy = 0,
        BostonRecompiled = 1,
    }

    public static class ExtendedFeatureNames
    {
        public const string Spectate = "spectate";
        public const string Adversarial = "adversarial";
        public const string GameMaster = "gm";
        public const string CustomLevels = "custom_levels";
        public const string ExtAPlayV1 = "ext_aplay_v1";

        public static readonly string[] AllFeatures = new[]
        {
            Spectate,
            Adversarial,
            GameMaster,
            CustomLevels,
            ExtAPlayV1,
        };
    }

    public sealed class ClientCapabilitySnapshot
    {
        public ClientKind ClientKind { get; set; }
        public string ClientVersion { get; set; }
        public string[] Capabilities { get; set; }
        public DateTime LastUpdatedUtc { get; set; }

        public bool HasCapability(string feature)
        {
            if (ClientKind != ClientKind.BostonRecompiled || string.IsNullOrEmpty(feature) || Capabilities == null)
            {
                return false;
            }

            for (var i = 0; i < Capabilities.Length; i++)
            {
                if (string.Equals(Capabilities[i], feature, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public sealed class PartyCapabilityEvaluation
    {
        public bool AllNewClients { get; set; }
        public bool Allowed { get; set; }
        public Guid[] MemberAccountIds { get; set; }
        public Guid[] LegacyAccountIds { get; set; }
        public Guid[] MissingCapabilityAccountIds { get; set; }
    }

    public sealed class ClientCapabilityRegistry
    {
        public static readonly ClientCapabilityRegistry Shared = new ClientCapabilityRegistry();

        private sealed class AccountRecord
        {
            public ClientKind ClientKind;
            public string ClientVersion;
            public HashSet<string> Capabilities;
            public HashSet<string> ActiveNewClientPeers;
            public DateTime LastUpdatedUtc;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<Guid, AccountRecord> _byAccount = new Dictionary<Guid, AccountRecord>();
        private readonly Dictionary<string, Guid> _peerToAccount = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

        public void RegisterAPlayConnect(Guid accountId, string peer, string deviceModel)
        {
            if (accountId == Guid.Empty)
            {
                return;
            }

            var isGodotWeb = !IsNullOrWhiteSpace(deviceModel)
                && deviceModel.Trim().StartsWith("GodotWeb", StringComparison.OrdinalIgnoreCase);
            var parsedVersion = ParseVersionFromDeviceModel(deviceModel);

            lock (_lock)
            {
                AccountRecord rec;
                if (!_byAccount.TryGetValue(accountId, out rec) || rec == null)
                {
                    rec = new AccountRecord
                    {
                        ClientKind = ClientKind.Legacy,
                        ClientVersion = string.Empty,
                        Capabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        ActiveNewClientPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        LastUpdatedUtc = DateTime.UtcNow,
                    };
                    _byAccount[accountId] = rec;
                }

                if (!IsNullOrWhiteSpace(peer))
                {
                    _peerToAccount[peer] = accountId;
                }

                if (isGodotWeb)
                {
                    rec.ClientKind = ClientKind.BostonRecompiled;
                    if (!IsNullOrWhiteSpace(parsedVersion))
                    {
                        rec.ClientVersion = parsedVersion;
                    }
                    if (!IsNullOrWhiteSpace(peer))
                    {
                        rec.ActiveNewClientPeers.Add(peer);
                    }
                    EnsureDefaultNewClientCapabilities(rec.Capabilities);
                }
                else
                {
                    // Legacy official client connected on APlay: clear new-client state unless another active new-client peer exists.
                    if (!IsNullOrWhiteSpace(peer))
                    {
                        rec.ActiveNewClientPeers.Remove(peer);
                    }
                    if (rec.ActiveNewClientPeers.Count == 0)
                    {
                        rec.ClientKind = ClientKind.Legacy;
                        rec.ClientVersion = string.Empty;
                        rec.Capabilities.Clear();
                    }
                }

                rec.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        public void RegisterHttpClientHeaders(Guid accountId, string clientVersion, string capabilitiesCsv)
        {
            if (accountId == Guid.Empty)
            {
                return;
            }

            if (IsNullOrWhiteSpace(clientVersion) && IsNullOrWhiteSpace(capabilitiesCsv))
            {
                return;
            }

            lock (_lock)
            {
                AccountRecord rec;
                if (!_byAccount.TryGetValue(accountId, out rec) || rec == null)
                {
                    rec = new AccountRecord
                    {
                        ClientKind = ClientKind.BostonRecompiled,
                        ClientVersion = string.Empty,
                        Capabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        ActiveNewClientPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        LastUpdatedUtc = DateTime.UtcNow,
                    };
                    _byAccount[accountId] = rec;
                }

                // Never upgrade an account to BostonRecompiled over HTTP if it already has an active Legacy APlay peer
                // (HTTP capability headers complement an active GodotWeb session or pre-APlay capability query).
                rec.ClientKind = ClientKind.BostonRecompiled;
                if (!IsNullOrWhiteSpace(clientVersion))
                {
                    var cv = clientVersion.Trim();
                    rec.ClientVersion = cv.Length > 32 ? cv.Substring(0, 32) : cv;
                }

                if (!IsNullOrWhiteSpace(capabilitiesCsv))
                {
                    var parts = capabilitiesCsv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var token = parts[i].Trim();
                        if (IsKnownCapability(token))
                        {
                            rec.Capabilities.Add(token);
                        }
                    }
                }
                else
                {
                    EnsureDefaultNewClientCapabilities(rec.Capabilities);
                }

                rec.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        public void RegisterPeerCapabilities(Guid accountId, string peer, string clientVersion, IList<string> capabilities)
        {
            if (accountId == Guid.Empty)
            {
                return;
            }

            lock (_lock)
            {
                AccountRecord rec;
                if (!_byAccount.TryGetValue(accountId, out rec) || rec == null)
                {
                    rec = new AccountRecord
                    {
                        ClientKind = ClientKind.BostonRecompiled,
                        ClientVersion = string.Empty,
                        Capabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        ActiveNewClientPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        LastUpdatedUtc = DateTime.UtcNow,
                    };
                    _byAccount[accountId] = rec;
                }

                rec.ClientKind = ClientKind.BostonRecompiled;
                if (!IsNullOrWhiteSpace(clientVersion))
                {
                    var cv = clientVersion.Trim();
                    rec.ClientVersion = cv.Length > 32 ? cv.Substring(0, 32) : cv;
                }
                if (!IsNullOrWhiteSpace(peer))
                {
                    _peerToAccount[peer] = accountId;
                    rec.ActiveNewClientPeers.Add(peer);
                }
                if (capabilities != null && capabilities.Count > 0)
                {
                    for (var i = 0; i < capabilities.Count; i++)
                    {
                        var token = capabilities[i];
                        if (!IsNullOrWhiteSpace(token) && IsKnownCapability(token.Trim()))
                        {
                            rec.Capabilities.Add(token.Trim());
                        }
                    }
                }
                else
                {
                    EnsureDefaultNewClientCapabilities(rec.Capabilities);
                }

                rec.LastUpdatedUtc = DateTime.UtcNow;
            }
        }

        public void UnregisterPeer(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return;
            }

            lock (_lock)
            {
                Guid accountId;
                if (_peerToAccount.TryGetValue(peer, out accountId))
                {
                    _peerToAccount.Remove(peer);
                    AccountRecord rec;
                    if (_byAccount.TryGetValue(accountId, out rec) && rec != null)
                    {
                        rec.ActiveNewClientPeers.Remove(peer);
                        if (rec.ActiveNewClientPeers.Count == 0)
                        {
                            rec.ClientKind = ClientKind.Legacy;
                            rec.ClientVersion = string.Empty;
                            rec.Capabilities.Clear();
                            rec.LastUpdatedUtc = DateTime.UtcNow;
                        }
                    }
                }
            }
        }

        public ClientCapabilitySnapshot GetSnapshot(Guid accountId)
        {
            if (accountId == Guid.Empty)
            {
                return new ClientCapabilitySnapshot
                {
                    ClientKind = ClientKind.Legacy,
                    ClientVersion = string.Empty,
                    Capabilities = new string[0],
                    LastUpdatedUtc = DateTime.MinValue,
                };
            }

            lock (_lock)
            {
                AccountRecord rec;
                if (!_byAccount.TryGetValue(accountId, out rec) || rec == null)
                {
                    return new ClientCapabilitySnapshot
                    {
                        ClientKind = ClientKind.Legacy,
                        ClientVersion = string.Empty,
                        Capabilities = new string[0],
                        LastUpdatedUtc = DateTime.MinValue,
                    };
                }

                var caps = new string[rec.Capabilities.Count];
                rec.Capabilities.CopyTo(caps);
                Array.Sort(caps, StringComparer.OrdinalIgnoreCase);

                return new ClientCapabilitySnapshot
                {
                    ClientKind = rec.ClientKind,
                    ClientVersion = rec.ClientVersion ?? string.Empty,
                    Capabilities = caps,
                    LastUpdatedUtc = rec.LastUpdatedUtc,
                };
            }
        }

        public bool IsNewClient(Guid accountId)
        {
            return GetSnapshot(accountId).ClientKind == ClientKind.BostonRecompiled;
        }

        public bool HasCapability(Guid accountId, string feature)
        {
            return GetSnapshot(accountId).HasCapability(feature);
        }

        public PartyCapabilityEvaluation EvaluateParty(Guid[] memberAccountIds, string requiredCapability)
        {
            var members = new List<Guid>();
            var legacy = new List<Guid>();
            var missing = new List<Guid>();

            if (memberAccountIds != null)
            {
                for (var i = 0; i < memberAccountIds.Length; i++)
                {
                    var id = memberAccountIds[i];
                    if (id == Guid.Empty || members.Contains(id))
                    {
                        continue;
                    }
                    members.Add(id);

                    var snap = GetSnapshot(id);
                    if (snap.ClientKind != ClientKind.BostonRecompiled)
                    {
                        legacy.Add(id);
                        missing.Add(id);
                    }
                    else if (!IsNullOrWhiteSpace(requiredCapability) && !snap.HasCapability(requiredCapability))
                    {
                        missing.Add(id);
                    }
                }
            }

            return new PartyCapabilityEvaluation
            {
                AllNewClients = legacy.Count == 0,
                Allowed = legacy.Count == 0 && missing.Count == 0,
                MemberAccountIds = members.ToArray(),
                LegacyAccountIds = legacy.ToArray(),
                MissingCapabilityAccountIds = missing.ToArray(),
            };
        }

        private static bool IsKnownCapability(string token)
        {
            if (IsNullOrWhiteSpace(token))
            {
                return false;
            }
            for (var i = 0; i < ExtendedFeatureNames.AllFeatures.Length; i++)
            {
                if (string.Equals(ExtendedFeatureNames.AllFeatures[i], token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static void EnsureDefaultNewClientCapabilities(HashSet<string> caps)
        {
            if (caps == null)
            {
                return;
            }
            for (var i = 0; i < ExtendedFeatureNames.AllFeatures.Length; i++)
            {
                caps.Add(ExtendedFeatureNames.AllFeatures[i]);
            }
        }

        private static string ParseVersionFromDeviceModel(string deviceModel)
        {
            if (IsNullOrWhiteSpace(deviceModel))
            {
                return string.Empty;
            }

            var trimmed = deviceModel.Trim();
            var slash = trimmed.IndexOf('/');
            if (slash >= 0 && slash + 1 < trimmed.Length)
            {
                return trimmed.Substring(slash + 1).Trim();
            }

            return "1.0";
        }

        private static bool IsNullOrWhiteSpace(string value)
        {
            if (value == null)
            {
                return true;
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i]))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
