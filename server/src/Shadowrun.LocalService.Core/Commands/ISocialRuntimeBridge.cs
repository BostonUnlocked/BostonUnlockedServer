using System;

namespace Shadowrun.LocalService.Core.Commands
{
    public interface ISocialRuntimeBridge
    {
        bool IsAccountOnline(Guid accountId);
        int GetOnlineAccountCount();
        Guid[] GetOnlineAccountIds();
        Guid[] GetGroupMemberAccountIds(Guid accountId);
        bool AreFriends(Guid accountIdA, Guid accountIdB);
        Guid[] GetFriendAccountIds(Guid accountId);
        int BroadcastAnnouncement(Guid senderAccountId, string formattedMessage);
        int BroadcastGlobalMessage(string category, string messageId, string title, string message);
    }
}
