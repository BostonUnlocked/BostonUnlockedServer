using System;
using System.IO;

namespace Shadowrun.LocalService.Core
{
public sealed class LocalServiceOptions
{
    // Dev toggle: flip this constant to enable local AI decision execution by default.
    public const bool DefaultEnableAiLogic = true;

    private string _dataDir;

    public LocalServiceOptions()
    {
        Host = "0.0.0.0";
        Port = 80;
        APlayPort = 5055;
        PhotonPort = 4530;
        WorkspaceRoot = Directory.GetCurrentDirectory();
        UseSqlite = true;
        MigrateJsonToSqlite = false;
        SqliteBusyTimeoutMs = 15000;
        StructuredLogRotationIntervalMinutes = 5;
        StructuredLogRetentionDays = 1;
        EnableMissionInstanceLogs = true;
        MissionLogRetentionDays = 1;
        UseFixedMissionSeeds = false;
        EnableDebugApi = false;
        DebugApiPort = 18080;
        DebugApiToken = null;
        GatewayAuthSecret = Environment.GetEnvironmentVariable("SRO_GATEWAY_AUTH_SECRET");
        AllowInsecureOpenAdminApi = false;
        RequireAdminForExtendedFeatures = ReadBoolFromEnvironment("SRO_REQUIRE_ADMIN_FOR_EXTENDED_FEATURES", true);
        PhotonStrictAuthDisconnectOnBlockedMutation = ReadBoolFromEnvironment("SRO_PHOTON_STRICT_AUTH", false);

        EnableAiLogic = DefaultEnableAiLogic;

        // The game root is also used to probe for official game assemblies.
        GameRootDir = "d:\\SteamLibrary\\steamapps\\common\\ShadowrunChronicles";

        // Prefer a portable bundle layout, then use the game installation path.
        var portableStreamingAssets = TryGetPortableSubdir("StreamingAssets");
        StreamingAssetsDir = !IsNullOrWhiteSpace(portableStreamingAssets)
            ? portableStreamingAssets
            : Path.Combine(Path.Combine(GameRootDir, "Shadowrun_Data"), "StreamingAssets");

        // Keep persistence outside build output by default.
        _dataDir = TryGetDefaultPersistentDataDir();
        ChatAdminConfigPath = Path.Combine(_dataDir, "chat-admins.json");
        EmailConfigPath = Path.Combine(_dataDir, "email-config.json");
        SqliteDatabasePath = Path.Combine(_dataDir, "localservice.sqlite");
    }

    public string Host { get; set; }
    public int Port { get; set; }
    public int APlayPort { get; set; }
    public int PhotonPort { get; set; }
    public string WorkspaceRoot { get; set; }

    public string GameRootDir { get; set; }
    public string StreamingAssetsDir { get; set; }
    public string ChatAdminConfigPath { get; set; }
    public string EmailConfigPath { get; set; }

    /// <summary>
    /// When true, the server simulation will attempt to run the local AI decision engine
    /// for AI-controlled teams instead of always issuing an end-turn command.
    /// </summary>
    public bool EnableAiLogic { get; set; }

    /// <summary>
    /// When true, the host will not write request logs to files.
    /// </summary>
    public bool DisableFileLogs { get; set; }
    public int StructuredLogRotationIntervalMinutes { get; set; }
    public int StructuredLogRetentionDays { get; set; }
    public bool EnableMissionInstanceLogs { get; set; }
    public int MissionLogRetentionDays { get; set; }
    public bool UseFixedMissionSeeds { get; set; }
    public bool EnableDebugApi { get; set; }
    public int DebugApiPort { get; set; }
    public string DebugApiToken { get; set; }
    public string GatewayAuthSecret { get; set; }
    public bool AllowInsecureOpenAdminApi { get; set; }
    public bool RequireAdminForExtendedFeatures { get; set; }
    public bool PhotonStrictAuthDisconnectOnBlockedMutation { get; set; }
    public bool UseSqlite { get; set; }
    public bool MigrateJsonToSqlite { get; set; }
    public string SqliteDatabasePath { get; set; }
    public int SqliteBusyTimeoutMs { get; set; }

    public string DataDir
    {
        get { return _dataDir; }
        set { _dataDir = value; }
    }

    public string CustomLevelsDir
    {
        get { return Path.Combine(_dataDir, "custom-levels"); }
    }

    public string LocalServiceRoot
    {
        get
        {
            // If the host is started from the repo's 'localservice' folder, don't duplicate it.
            // Expected structure for localservice root: contains 'config' and 'static-data' directories.
            try
            {
                var configDir = Path.Combine(WorkspaceRoot, "config");
                var staticDataDir = Path.Combine(WorkspaceRoot, "static-data");

                // In the repo layout we often run from ./server which has config/ and static-data/,
                // while logs/ live alongside the built executable.
                if (Directory.Exists(configDir) && Directory.Exists(staticDataDir))
                {
                    return WorkspaceRoot;
                }
            }
            catch
            {
                // Fall through to default behavior.
            }

            return Path.Combine(WorkspaceRoot, "localservice");
        }
    }

    public string ConfigDir
    {
        get
        {
            var portable = TryGetPortableSubdir("config");
            return !IsNullOrWhiteSpace(portable) ? portable : Path.Combine(LocalServiceRoot, "config");
        }
    }

    public string StaticDataDir
    {
        get
        {
            var portable = TryGetPortableSubdir("static-data");
            if (!IsNullOrWhiteSpace(portable))
            {
                return portable;
            }

            return Path.Combine(LocalServiceRoot, "static-data");
        }
    }

    public string LogDir
    {
        get
        {
            // Logs are always generated alongside the executable for portable builds.
            var baseDir = SafeGetBaseDirectory();
            if (!IsNullOrWhiteSpace(baseDir))
            {
                return Path.Combine(baseDir, "logs");
            }
            return Path.Combine(LocalServiceRoot, "logs");
        }
    }

    public string EventsLogPrefix { get { return Path.Combine(LogDir, "events"); } }
    public string DiagnosticsLogPrefix { get { return Path.Combine(LogDir, "diagnostics"); } }
    public string PlayerBugReportsLogPrefix { get { return Path.Combine(LogDir, "player-bugs"); } }
    public string MissionLogDir { get { return Path.Combine(LogDir, "missions"); } }

    private string TryGetPortableSubdir(string name)
    {
        try
        {
            var baseDir = SafeGetBaseDirectory();
            if (IsNullOrWhiteSpace(baseDir))
            {
                return null;
            }

            // Portable layout: <exeDir>/Resources/<name>
            var resourcesDir = Path.Combine(baseDir, "Resources");
            var candidate = Path.Combine(resourcesDir, name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        catch
        {
        }
        return null;
    }

    private static string SafeGetBaseDirectory()
    {
        try
        {
            return AppDomain.CurrentDomain.BaseDirectory;
        }
        catch
        {
            return null;
        }
    }

    private string TryGetDefaultPersistentDataDir()
    {
        // Prefer an existing ./data next to the current working directory for dev convenience.
        try
        {
            if (!IsNullOrWhiteSpace(WorkspaceRoot))
            {
                var local = Path.Combine(WorkspaceRoot, "data");
                if (Directory.Exists(local))
                {
                    return local;
                }
            }
        }
        catch
        {
        }

        // Otherwise keep data outside build output so it persists across rebuilds.
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!IsNullOrWhiteSpace(appData))
            {
                return Path.Combine(Path.Combine(appData, "ShadowrunLocalService"), "data");
            }
        }
        catch
        {
        }

        // Last resort: relative to current working directory.
        return Path.Combine(Directory.GetCurrentDirectory(), "data");
    }

    private static bool IsNullOrWhiteSpace(string value)
    {
        return value == null || value.Trim().Length == 0;
    }

    private static bool ReadBoolFromEnvironment(string variableName, bool fallback)
    {
        try
        {
            var raw = Environment.GetEnvironmentVariable(variableName);
            if (IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            var trimmed = raw.Trim();
            bool parsed;
            if (bool.TryParse(trimmed, out parsed))
            {
                return parsed;
            }

            if (string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "no", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        catch
        {
        }

        return fallback;
    }
}

}
