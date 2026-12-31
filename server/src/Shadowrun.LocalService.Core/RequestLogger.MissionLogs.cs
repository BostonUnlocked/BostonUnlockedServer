using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Shadowrun.LocalService.Core
{
    public sealed partial class RequestLogger
    {
        public sealed class MissionLogSession
        {
            public MissionLogSession(
                string missionInstanceId,
                string filePath,
                string fileName,
                string mode,
                string mapName,
                string coopGroupName,
                string hostUsername,
                DateTimeOffset createdUtc)
            {
                MissionInstanceId = missionInstanceId;
                FilePath = filePath;
                FileName = fileName;
                Mode = mode;
                MapName = mapName;
                CoopGroupName = coopGroupName;
                HostUsername = hostUsername;
                CreatedUtc = createdUtc;
            }

            public string MissionInstanceId { get; private set; }
            public string FilePath { get; private set; }
            public string FileName { get; private set; }
            public string Mode { get; private set; }
            public string MapName { get; private set; }
            public string CoopGroupName { get; private set; }
            public string HostUsername { get; private set; }
            public DateTimeOffset CreatedUtc { get; private set; }
        }

        private sealed class MissionLogContext
        {
            public string MissionInstanceId;
            public string FilePath;
            public string FileName;
            public string Mode;
            public string MapName;
            public string CoopGroupName;
            public string HostUsername;
            public string HostAccountId;
            public DateTimeOffset CreatedUtc;
            public long SequenceNumber;
            public HashSet<string> Peers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> ConnectionHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly HashSet<string> ReservedWindowsFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        private string _missionLogsDir;
        private bool _missionLoggingEnabled;
        private TimeSpan _missionLogRetentionPeriod = TimeSpan.FromDays(1);
        private readonly object _missionLogLock = new object();
        private readonly Dictionary<string, MissionLogContext> _missionLogById = new Dictionary<string, MissionLogContext>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _missionIdByPeer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _missionIdByConnectionHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _missionIdByCoopGroup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _activeMissionFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool MissionLoggingEnabled
        {
            get { return _missionLoggingEnabled; }
        }

        public string MissionLogsDir
        {
            get { return _missionLogsDir; }
        }

        private void InitializeMissionLogging(string missionLogsDir, int missionLogRetentionDays)
        {
            _missionLogRetentionPeriod = TimeSpan.FromDays(missionLogRetentionDays > 0 ? missionLogRetentionDays : 1);
            if (IsNullOrWhiteSpace(missionLogsDir))
            {
                _missionLogsDir = null;
                _missionLoggingEnabled = false;
                return;
            }

            _missionLogsDir = missionLogsDir;
            _missionLoggingEnabled = true;
            try
            {
                Directory.CreateDirectory(_missionLogsDir);
            }
            catch
            {
            }
        }

        public MissionLogSession StartMissionLog(
            string mode,
            string mapName,
            string hostCharacterName,
            string hostDisplayName,
            string hostAccountId,
            string hostPeer,
            string coopGroupName,
            uint[] initialSeeds)
        {
            if (!_missionLoggingEnabled)
            {
                return null;
            }

            var utcNow = DateTimeOffset.UtcNow;
            var missionInstanceId = Guid.NewGuid().ToString("N");
            var effectiveHostName = !IsNullOrWhiteSpace(hostCharacterName)
                ? hostCharacterName
                : (!IsNullOrWhiteSpace(hostDisplayName) ? hostDisplayName : "unknown");

            var sanitizedMapName = SanitizeMissionLogFileNamePart(mapName, "unknown-mission", 64);
            var sanitizedHostName = SanitizeMissionLogFileNamePart(effectiveHostName, "unknown", 48);
            var timestampSegment = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

            string filePath;
            string fileName;
            var activeMissionPaths = SnapshotActiveMissionFilePaths();

            lock (_writeLock)
            {
                try
                {
                    Directory.CreateDirectory(_missionLogsDir);
                }
                catch
                {
                }

                CleanupMissionLogFiles_NoLock(utcNow, activeMissionPaths);
                filePath = ReserveUniqueMissionLogPath_NoLock(timestampSegment, sanitizedMapName, sanitizedHostName, activeMissionPaths);
                fileName = Path.GetFileName(filePath);
            }

            var resolvedHostConnHash = ResolveConnectionHashForPeer(hostPeer);

            var context = new MissionLogContext();
            context.MissionInstanceId = missionInstanceId;
            context.FilePath = filePath;
            context.FileName = fileName;
            context.Mode = !IsNullOrWhiteSpace(mode) ? mode : "solo";
            context.MapName = mapName ?? string.Empty;
            context.CoopGroupName = NullIfWhiteSpace(coopGroupName);
            context.HostUsername = effectiveHostName;
            context.HostAccountId = NormalizeGuidish(hostAccountId);
            context.CreatedUtc = utcNow;

            lock (_missionLogLock)
            {
                _missionLogById[missionInstanceId] = context;
                _activeMissionFilePaths.Add(filePath);

                if (!IsNullOrWhiteSpace(coopGroupName))
                {
                    _missionIdByCoopGroup[coopGroupName] = missionInstanceId;
                }

                if (!IsNullOrWhiteSpace(hostPeer))
                {
                    BindPeerToContext_NoLock(context, hostPeer, resolvedHostConnHash);
                }
            }

            var session = new MissionLogSession(
                missionInstanceId,
                filePath,
                fileName,
                context.Mode,
                context.MapName,
                context.CoopGroupName,
                effectiveHostName,
                utcNow);

            Log(new
            {
                ts = utcNow.ToString("o", CultureInfo.InvariantCulture),
                type = "mission-log-start",
                missionInstanceId = missionInstanceId,
                missionLogFile = fileName,
                mode = context.Mode,
                mapName = context.MapName,
                coopGroupName = context.CoopGroupName,
                peer = hostPeer,
                accountId = context.HostAccountId,
                hostAccountId = context.HostAccountId,
                hostCharacterName = NullIfWhiteSpace(hostCharacterName),
                hostDisplayName = NullIfWhiteSpace(hostDisplayName),
                sanitizedMapName = sanitizedMapName,
                sanitizedHostUsername = sanitizedHostName,
                seeds = initialSeeds,
                seedsHex = FormatSeedsHex(initialSeeds),
            });

            return session;
        }

        public void AttachPeerToMissionLog(string missionInstanceId, string peer, string connectionHash)
        {
            if (!_missionLoggingEnabled || IsNullOrWhiteSpace(missionInstanceId) || IsNullOrWhiteSpace(peer))
            {
                return;
            }

            var resolvedConnHash = !IsNullOrWhiteSpace(connectionHash) ? connectionHash : ResolveConnectionHashForPeer(peer);

            lock (_missionLogLock)
            {
                MissionLogContext context;
                if (!_missionLogById.TryGetValue(missionInstanceId, out context) || context == null)
                {
                    return;
                }

                BindPeerToContext_NoLock(context, peer, resolvedConnHash);
            }
        }

        public void DetachPeerFromMissionLog(string missionInstanceId, string peer)
        {
            if (!_missionLoggingEnabled || IsNullOrWhiteSpace(peer))
            {
                return;
            }

            var resolvedConnHash = ResolveConnectionHashForPeer(peer);

            lock (_missionLogLock)
            {
                string mappedMissionId;
                if (_missionIdByPeer.TryGetValue(peer, out mappedMissionId))
                {
                    if (IsNullOrWhiteSpace(missionInstanceId) || string.Equals(mappedMissionId, missionInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _missionIdByPeer.Remove(peer);
                        MissionLogContext context;
                        if (_missionLogById.TryGetValue(mappedMissionId, out context) && context != null)
                        {
                            context.Peers.Remove(peer);
                        }
                    }
                }

                if (!IsNullOrWhiteSpace(resolvedConnHash))
                {
                    string mappedByHash;
                    if (_missionIdByConnectionHash.TryGetValue(resolvedConnHash, out mappedByHash))
                    {
                        if (IsNullOrWhiteSpace(missionInstanceId) || string.Equals(mappedByHash, missionInstanceId, StringComparison.OrdinalIgnoreCase))
                        {
                            _missionIdByConnectionHash.Remove(resolvedConnHash);
                            MissionLogContext context;
                            if (_missionLogById.TryGetValue(mappedByHash, out context) && context != null)
                            {
                                context.ConnectionHashes.Remove(resolvedConnHash);
                            }
                        }
                    }
                }
            }
        }

        public void LogMissionOnly(string missionInstanceId, string defaultLevel, object payload)
        {
            if (!_missionLoggingEnabled || IsNullOrWhiteSpace(missionInstanceId))
            {
                return;
            }

            string filePath;
            long missionSeq;
            lock (_missionLogLock)
            {
                MissionLogContext context;
                if (!_missionLogById.TryGetValue(missionInstanceId, out context) || context == null || IsNullOrWhiteSpace(context.FilePath))
                {
                    return;
                }

                filePath = context.FilePath;
                context.SequenceNumber++;
                missionSeq = context.SequenceNumber;
            }

            var utcNow = DateTimeOffset.UtcNow;
            var raw = ToDictionary(payload);
            var record = NormalizePayload(MissionStream, IsNullOrWhiteSpace(defaultLevel) ? "info" : defaultLevel, raw, utcNow);
            record["missionInstanceId"] = missionInstanceId;
            record["missionSeq"] = missionSeq;
            var json = Json.Serialize(record);

            lock (_writeLock)
            {
                try
                {
                    File.AppendAllText(filePath, json + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        public void EndMissionLog(string missionInstanceId, string reason, object finalSummary)
        {
            if (!_missionLoggingEnabled || IsNullOrWhiteSpace(missionInstanceId))
            {
                return;
            }

            MissionLogContext removed = null;
            long finalSeq = 0;
            lock (_missionLogLock)
            {
                if (!_missionLogById.TryGetValue(missionInstanceId, out removed) || removed == null)
                {
                    return;
                }

                removed.SequenceNumber++;
                finalSeq = removed.SequenceNumber;

                _missionLogById.Remove(missionInstanceId);
                if (!IsNullOrWhiteSpace(removed.FilePath))
                {
                    _activeMissionFilePaths.Remove(removed.FilePath);
                }

                if (!IsNullOrWhiteSpace(removed.CoopGroupName))
                {
                    string mappedCoop;
                    if (_missionIdByCoopGroup.TryGetValue(removed.CoopGroupName, out mappedCoop)
                        && string.Equals(mappedCoop, missionInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _missionIdByCoopGroup.Remove(removed.CoopGroupName);
                    }
                }

                foreach (var peer in removed.Peers)
                {
                    string mappedPeer;
                    if (_missionIdByPeer.TryGetValue(peer, out mappedPeer)
                        && string.Equals(mappedPeer, missionInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _missionIdByPeer.Remove(peer);
                    }
                }

                foreach (var connHash in removed.ConnectionHashes)
                {
                    string mappedHash;
                    if (_missionIdByConnectionHash.TryGetValue(connHash, out mappedHash)
                        && string.Equals(mappedHash, missionInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _missionIdByConnectionHash.Remove(connHash);
                    }
                }
            }

            var utcNow = DateTimeOffset.UtcNow;
            var durationMs = (long)Math.Max(0.0, (utcNow - removed.CreatedUtc).TotalMilliseconds);

            var payload = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            payload["ts"] = utcNow.ToString("o", CultureInfo.InvariantCulture);
            payload["type"] = "mission-log-end";
            payload["missionInstanceId"] = removed.MissionInstanceId;
            payload["missionLogFile"] = removed.FileName;
            payload["mode"] = removed.Mode;
            payload["mapName"] = removed.MapName;
            payload["coopGroupName"] = removed.CoopGroupName;
            payload["hostAccountId"] = removed.HostAccountId;
            payload["reason"] = reason ?? string.Empty;
            payload["durationMs"] = durationMs;
            payload["totalRecords"] = finalSeq;
            if (finalSummary != null)
            {
                payload["summary"] = finalSummary;
            }

            var record = NormalizePayload(MissionStream, "info", payload, utcNow);
            record["missionInstanceId"] = removed.MissionInstanceId;
            record["missionSeq"] = finalSeq;
            var json = Json.Serialize(record);

            lock (_writeLock)
            {
                try
                {
                    if (!IsNullOrWhiteSpace(removed.FilePath))
                    {
                        File.AppendAllText(removed.FilePath, json + Environment.NewLine, Encoding.UTF8);
                    }
                }
                catch
                {
                }
            }
        }

        public static string SanitizeMissionLogFileNamePart(string value, string fallback, int maxLength)
        {
            var effectiveFallback = !IsNullOrWhiteSpace(fallback) ? fallback : "unknown";
            if (IsNullOrWhiteSpace(value))
            {
                return effectiveFallback;
            }

            var trimmed = value.Trim();
            var sb = new StringBuilder(trimmed.Length);
            var previousWasReplacement = false;

            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                var isSafe = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '_'
                    || c == '-';

                if (isSafe)
                {
                    sb.Append(c);
                    previousWasReplacement = false;
                }
                else
                {
                    if (!previousWasReplacement && sb.Length > 0)
                    {
                        sb.Append('-');
                        previousWasReplacement = true;
                    }
                }
            }

            var cleaned = sb.ToString().Trim('-', '_');
            if (maxLength > 0 && cleaned.Length > maxLength)
            {
                cleaned = cleaned.Substring(0, maxLength).Trim('-', '_');
            }

            if (IsNullOrWhiteSpace(cleaned))
            {
                return effectiveFallback;
            }

            if (ReservedWindowsFileNames.Contains(cleaned))
            {
                cleaned = "n-" + cleaned;
            }

            return cleaned;
        }

        public static DateTimeOffset? TryParseMissionLogTimestampUtc(string path)
        {
            if (IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var name = Path.GetFileNameWithoutExtension(path);
            if (IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var sepIndex = name.IndexOf('_');
            if (sepIndex != 16)
            {
                return null;
            }

            var timestampText = name.Substring(0, 16);
            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParseExact(timestampText, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed))
            {
                return null;
            }

            return parsed.ToUniversalTime();
        }

        public static string[] FormatSeedsHex(uint[] seeds)
        {
            if (seeds == null || seeds.Length == 0)
            {
                return null;
            }

            var hex = new string[seeds.Length];
            for (var i = 0; i < seeds.Length; i++)
            {
                hex[i] = "0x" + seeds[i].ToString("X8", CultureInfo.InvariantCulture);
            }
            return hex;
        }

        private string ReserveUniqueMissionLogPath_NoLock(string timestampSegment, string sanitizedMapName, string sanitizedHostName, HashSet<string> activeMissionPaths)
        {
            var baseName = timestampSegment + "_" + sanitizedMapName + "_" + sanitizedHostName;
            var candidate = Path.Combine(_missionLogsDir, baseName + ".jsonl");

            var suffix = 2;
            while (File.Exists(candidate) || (activeMissionPaths != null && activeMissionPaths.Contains(candidate)))
            {
                candidate = Path.Combine(_missionLogsDir, baseName + "_" + suffix.ToString(CultureInfo.InvariantCulture) + ".jsonl");
                suffix++;
            }

            try
            {
                using (File.Open(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                }
            }
            catch
            {
            }

            return candidate;
        }

        private void BindPeerToContext_NoLock(MissionLogContext context, string peer, string connectionHash)
        {
            if (context == null || IsNullOrWhiteSpace(peer))
            {
                return;
            }

            string previousMissionId;
            if (_missionIdByPeer.TryGetValue(peer, out previousMissionId)
                && !string.Equals(previousMissionId, context.MissionInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                MissionLogContext previousContext;
                if (_missionLogById.TryGetValue(previousMissionId, out previousContext) && previousContext != null)
                {
                    previousContext.Peers.Remove(peer);
                }
            }

            _missionIdByPeer[peer] = context.MissionInstanceId;
            context.Peers.Add(peer);

            if (!IsNullOrWhiteSpace(connectionHash))
            {
                string previousHashMissionId;
                if (_missionIdByConnectionHash.TryGetValue(connectionHash, out previousHashMissionId)
                    && !string.Equals(previousHashMissionId, context.MissionInstanceId, StringComparison.OrdinalIgnoreCase))
                {
                    MissionLogContext previousHashContext;
                    if (_missionLogById.TryGetValue(previousHashMissionId, out previousHashContext) && previousHashContext != null)
                    {
                        previousHashContext.ConnectionHashes.Remove(connectionHash);
                    }
                }

                _missionIdByConnectionHash[connectionHash] = context.MissionInstanceId;
                context.ConnectionHashes.Add(connectionHash);
            }
        }

        private string ResolveConnectionHashForPeer(string peer)
        {
            if (IsNullOrWhiteSpace(peer))
            {
                return null;
            }

            var context = ResolveContext("aplay", peer, null);
            return context != null && !IsNullOrWhiteSpace(context.ConnectionHash)
                ? context.ConnectionHash
                : null;
        }

        private HashSet<string> SnapshotActiveMissionFilePaths()
        {
            if (!_missionLoggingEnabled)
            {
                return null;
            }

            lock (_missionLogLock)
            {
                if (_activeMissionFilePaths.Count == 0)
                {
                    return null;
                }

                return new HashSet<string>(_activeMissionFilePaths, StringComparer.OrdinalIgnoreCase);
            }
        }

        private bool TryResolveMissionLogWriteTarget(
            string streamName,
            Dictionary<string, object> raw,
            Dictionary<string, object> normalized,
            out string filePath,
            out string missionInstanceId,
            out long missionSeq)
        {
            filePath = null;
            missionInstanceId = null;
            missionSeq = 0;

            if (!_missionLoggingEnabled)
            {
                return false;
            }

            var explicitMissionId = GetString(raw, "missionInstanceId");
            if (IsNullOrWhiteSpace(explicitMissionId))
            {
                explicitMissionId = GetString(normalized, "missionInstanceId");
            }

            var coopGroupName = GetString(raw, "coopGroupName");
            if (IsNullOrWhiteSpace(coopGroupName))
            {
                coopGroupName = GetString(raw, "coopGroup");
            }

            var peer = GetString(raw, "peer");
            var connectionHash = GetString(normalized, "connectionHash");

            lock (_missionLogLock)
            {
                if (_missionLogById.Count == 0)
                {
                    return false;
                }

                MissionLogContext target = null;

                // 1. Explicit missionInstanceId always takes absolute precedence.
                if (!IsNullOrWhiteSpace(explicitMissionId))
                {
                    _missionLogById.TryGetValue(explicitMissionId, out target);
                    if (target == null)
                    {
                        return false;
                    }
                }
                else if (!IsNullOrWhiteSpace(coopGroupName))
                {
                    // 2. Explicit coopGroupName routes strictly to that coop mission instance.
                    string mappedId;
                    if (_missionIdByCoopGroup.TryGetValue(coopGroupName, out mappedId) && !IsNullOrWhiteSpace(mappedId))
                    {
                        _missionLogById.TryGetValue(mappedId, out target);
                    }
                    if (target == null)
                    {
                        return false;
                    }
                }
                else
                {
                    // 3. Peer / connectionHash routing only for mission-relevant components.
                    if (!IsMissionRelevantRecordForPeerRouting(streamName, raw, normalized))
                    {
                        return false;
                    }

                    string mappedId = null;
                    if (!IsNullOrWhiteSpace(peer))
                    {
                        _missionIdByPeer.TryGetValue(peer, out mappedId);
                    }
                    if (IsNullOrWhiteSpace(mappedId) && !IsNullOrWhiteSpace(connectionHash))
                    {
                        _missionIdByConnectionHash.TryGetValue(connectionHash, out mappedId);
                    }

                    if (!IsNullOrWhiteSpace(mappedId))
                    {
                        _missionLogById.TryGetValue(mappedId, out target);
                    }
                }

                if (target == null || IsNullOrWhiteSpace(target.FilePath))
                {
                    return false;
                }

                target.SequenceNumber++;
                filePath = target.FilePath;
                missionInstanceId = target.MissionInstanceId;
                missionSeq = target.SequenceNumber;
                return true;
            }
        }

        private static bool IsMissionRelevantRecordForPeerRouting(string streamName, Dictionary<string, object> raw, Dictionary<string, object> normalized)
        {
            if (string.Equals(streamName, PlayerBugsStream, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var protocol = GetString(normalized, "protocol");
            if (string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "photon", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var component = GetString(normalized, "component");
            if (IsNullOrWhiteSpace(component))
            {
                return false;
            }

            if (string.Equals(component, "sim", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("sim-", StringComparison.OrdinalIgnoreCase)
                || string.Equals(component, "ai", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("mission-", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("coop-mission-", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("coop-henchman-", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("coop-disconnect-", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("henchman-selection-", StringComparison.OrdinalIgnoreCase)
                || component.StartsWith("aplay-solo-start-", StringComparison.OrdinalIgnoreCase)
                || string.Equals(component, "aplay-mission-command", StringComparison.OrdinalIgnoreCase)
                || string.Equals(component, "aplay-preparematch-decoded", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(component, "metagameplay", StringComparison.OrdinalIgnoreCase))
            {
                var action = GetString(normalized, "action");
                return ContainsWord(action, "mission");
            }

            if (string.Equals(component, "aplay-conn", StringComparison.OrdinalIgnoreCase))
            {
                var msg = GetString(normalized, "message");
                return ContainsWord(msg, "socket closed");
            }

            if (string.Equals(component, "aplay-frame-sent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(component, "aplay-frame-send-disconnected", StringComparison.OrdinalIgnoreCase))
            {
                var note = GetString(raw, "note");
                if (IsNullOrWhiteSpace(note))
                {
                    note = GetString(normalized, "message");
                }
                return IsMissionRelevantSentFrameNote(note);
            }

            return false;
        }

        private static bool IsMissionRelevantSentFrameNote(string note)
        {
            if (IsNullOrWhiteSpace(note))
            {
                return false;
            }

            if (ContainsWord(note, "KeepAlive")
                || ContainsWord(note, "HubCommunicationObject")
                || ContainsWord(note, "SendHubCommunicationObjectToClient")
                || ContainsWord(note, "AccountCommunicationObject")
                || ContainsWord(note, "CreationInfoChanged")
                || ContainsWord(note, "SendMetagameplayDataSnapshotToClient")
                || ContainsWord(note, "SendHenchmanCollectionToClient")
                || ContainsWord(note, "InteractedWithNpcMessage"))
            {
                return false;
            }

            return ContainsWord(note, "StartMissionAccepted")
                || ContainsWord(note, "StartMissionCancelled")
                || ContainsWord(note, "StartMissionForClients")
                || ContainsWord(note, "GameworldCommunicationObject")
                || ContainsWord(note, "MissionInstanceCommunicationObject")
                || ContainsWord(note, "MissionCommandCommunicationObject")
                || ContainsWord(note, "gameworld communication object")
                || ContainsWord(note, "mission instance communication object")
                || ContainsWord(note, "mission command communication object")
                || ContainsWord(note, "sim:")
                || ContainsWord(note, "LootPreview")
                || ContainsWord(note, "GotMissionReward")
                || ContainsWord(note, "after LeaveMission");
        }

        private void CleanupMissionLogFiles_NoLock(DateTimeOffset utcNow, HashSet<string> activeMissionPaths)
        {
            if (!_missionLoggingEnabled || IsNullOrWhiteSpace(_missionLogsDir) || !Directory.Exists(_missionLogsDir))
            {
                return;
            }

            if (_missionLogRetentionPeriod <= TimeSpan.Zero)
            {
                return;
            }

            var cutoffUtc = utcNow - _missionLogRetentionPeriod;
            string[] files;
            try
            {
                files = Directory.GetFiles(_missionLogsDir, "*.jsonl");
            }
            catch
            {
                return;
            }

            for (var i = 0; i < files.Length; i++)
            {
                var filePath = files[i];
                if (activeMissionPaths != null && activeMissionPaths.Contains(filePath))
                {
                    continue;
                }

                DateTimeOffset lastWriteUtc;
                try
                {
                    lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);
                }
                catch
                {
                    continue;
                }

                var parsedTimestampUtc = TryParseMissionLogTimestampUtc(filePath);
                var referenceUtc = parsedTimestampUtc.HasValue && parsedTimestampUtc.Value > lastWriteUtc
                    ? parsedTimestampUtc.Value
                    : lastWriteUtc;

                if (referenceUtc >= cutoffUtc)
                {
                    continue;
                }

                try
                {
                    File.Delete(filePath);
                }
                catch
                {
                }
            }
        }
    }
}
