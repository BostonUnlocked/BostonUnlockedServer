using System;

namespace Shadowrun.LocalService.Core.Persistence
{
    public enum SessionAuthMethod
    {
        Unknown = 0,
        LegacySteamTicket = 1,
        CliffhangerPassword = 2,
        WebGatewaySteamOpenId = 3,
    }

    public interface ISessionAuthMetadataMap
    {
        void SetIdentityForSession(string sessionHash, string identityHash, SessionAuthMethod authMethod);
        bool TryGetSessionInfo(string sessionHash, out string identityHash, out SessionAuthMethod authMethod);
        bool RemoveSession(string sessionHash);
    }
}
