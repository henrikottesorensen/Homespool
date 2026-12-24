using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

using Homespool.Host.Accounts;
using Homespool.Host.Authentication;
using Homespool.Host.Authorisation;
using Homespool.Host.Localisation;
using Homespool.Model.Entities;

namespace Homespool.Host.Pages.Admin.Invites;

/// <summary>
/// Admin-only list of invitations, with a revoke action. Revoke is a soft-expire (see
/// <see cref="InvitationService.RevokeAsync"/>), so a revoked invite shows here as "Expired".
/// </summary>
[Authorize(Policy = Policies.Administrator)]
[RequireRecentProof]
public class IndexModel : StatusMessagePageModel
{
    private readonly InvitationService _invitationService;
    private readonly TeamService _teamService;
    private readonly TimeProvider _time;
    private readonly IStringLocalizer<SharedResource> _localiser;

    public IndexModel(InvitationService invitationService, TeamService teamService,
                      TimeProvider time,
                      IStringLocalizer<SharedResource> localiser)
    {
        _invitationService = invitationService;
        _teamService = teamService;
        _time = time;
        _localiser = localiser;
    }

    public IReadOnlyList<Invitation> Invitations { get; private set; } = [];

    private IReadOnlyDictionary<int, string> _teamNames = new Dictionary<int, string>();

    /// <summary>Outstanding / Used / Expired, derived from the invite's timestamps.</summary>
    public string StatusOf(Invitation invitation)
    {
        if (invitation.UsedAt is not null)
        {
            return "Used";
        }

        return invitation.ExpiresAt <= _time.GetUtcNow() ? "Expired" : "Outstanding";
    }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Invitations = await _invitationService.ListAsync(cancellationToken);

        Dictionary<int, string> names = new();
        foreach (Team team in await _teamService.GetAllTeamsAsync(cancellationToken))
        {
            names[team.Id] = team.Name ?? _localiser["Common_TeamNumbered", team.Id].Value;
        }

        _teamNames = names;
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid uuid, CancellationToken cancellationToken)
    {
        bool revoked = await _invitationService.RevokeAsync(uuid, cancellationToken);

        StatusMessage = revoked ? _localiser["Invites_Revoked"] : _localiser["Invites_NothingToRevoke"];
        StatusMessageKind = revoked ? StatusKind.Success : StatusKind.Warning;

        return RedirectToPage();
    }

    /// <summary>Human label for the invite's target: an existing team, or a brand-new account.</summary>
    public string TargetOf(Invitation invitation)
    {
        if (invitation.TeamId is not int teamId)
        {
            return _localiser["Invites_NewAccount"];
        }

        return _teamNames.TryGetValue(teamId, out string? name) ?
            name :
            _localiser["Common_TeamNumbered", teamId].Value;
    }
}
