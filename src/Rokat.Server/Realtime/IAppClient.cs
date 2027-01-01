using Rokat.Contracts;

namespace Rokat.Server.Realtime;

/// <summary>Delivers application events and transient presence updates to connected clients.</summary>
public interface IAppClient
{
    Task ProfileChanged(ProfileChanged notification);
    Task ProfileSettingsChanged(ProfileSettingsChangedNotice notification);
    Task MemberPresenceChanged(MemberPresenceChanged notification);
    Task GameActivityChanged(GameActivityChanged notification);
    Task VoicePresenceChanged(VoicePresenceChanged notification);
    Task ServerInfoChanged(ServerInfoResponse serverInfo);
    Task MediaQualityChanged(ServerMediaQualityDto policy);
    Task AfkSettingsChanged(AfkSettingsDto settings);
    Task AutoModSettingsChanged(AutoModSettingsDto settings);
    Task ChannelEvent(ChannelEventDto @event);
    Task Typing(TypingEvent @event);
    Task ChannelParticipantsChanged(ChannelParticipantsChanged notice);
    Task MemberModerationNoticeReceived(MemberModerationNotice notice);
}
