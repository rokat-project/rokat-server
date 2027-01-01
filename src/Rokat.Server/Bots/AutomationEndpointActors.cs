using Rokat.Application.Security;

namespace Rokat.Server.Bots;

/// <summary>Reads the ordinary profile session already authorized by the administration HTTP adapter.</summary>
internal static class AutomationEndpointActors
{
    internal static Guid AdministrationSession(HttpContext context)
    {
        return context.Items.TryGetValue(typeof(AdministrationPrincipal), out var value) &&
               value is AdministrationPrincipal actor
            ? actor.SessionId
            : throw new SessionRevokedException();
    }
}
