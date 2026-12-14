using Hive.Domain.Identity;
using Hive.Server.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Hive.Server.Hubs;

/// <summary>
/// Real-time state-change notification hub. Group membership is assigned strictly on the
/// server from the authenticated user's identity; no client-callable JoinGroup method exists.
/// </summary>
[Authorize(Policy = HiveAuthPolicies.UserOnly)]
public sealed class StateHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (Context.User is not null)
        {
            var actor = Context.User.ToActorIdentity();

            if (!string.IsNullOrWhiteSpace(actor.UserSid))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, $"user:{actor.UserSid}");
            }

            // Site-wide events name every PC at the site, so only people who may see all PCs receive them;
            // everyone else gets just the events addressed to them.
            var seesAllPcs = ScopeAuthorizationService.CanViewAllWorkstations(actor);
            if (seesAllPcs && actor.AllSitesAccess)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, "site:*");
            }
            else if (seesAllPcs)
            {
                foreach (var siteId in actor.AllowedSiteIds)
                {
                    await Groups.AddToGroupAsync(Context.ConnectionId, $"site:{siteId}");
                }
            }
        }

        await base.OnConnectedAsync();
    }
}
