using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class InvitationReachE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TenantHarness _tenants;

    public InvitationReachE2ETests(TaskLaunchApiFactory factory) { _tenants = new TenantHarness(factory); }

    [Fact]
    public async Task Invitation_reissue_route_is_not_registered()
    {
        var actor = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((actor, TeamRole.Owner));
        using var response = await _tenants.SendAsync(HttpMethod.Post,
            $"/api/teams/invitations/{Guid.NewGuid()}/regenerate", actor, teamId);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_admin_cannot_revoke_an_owner_invitation()
    {
        var team = await SeedTeamAsync();
        var invitation = await SeedInvitationAsync(team.Owner, team.TeamId, TeamRole.Owner);

        using var revoke = await _tenants.SendAsync(HttpMethod.Delete,
            $"/api/teams/invitations/{invitation.Id}", team.Admin, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await TenantHarness.DescribeAsync(revoke));
        (await CodeOfAsync(revoke)).ShouldBe("invitation_outranks_actor");
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_admin_can_revoke_an_invitation_they_sent()
    {
        var team = await SeedTeamAsync();
        var invitation = await SeedInvitationAsync(team.Admin, team.TeamId, TeamRole.Admin);

        using var revoke = await _tenants.SendAsync(HttpMethod.Delete,
            $"/api/teams/invitations/{invitation.Id}", team.Admin, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent, await TenantHarness.DescribeAsync(revoke));
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_owner_can_revoke_an_invitation_sent_by_an_admin()
    {
        var team = await SeedTeamAsync();
        var invitation = await SeedInvitationAsync(team.Admin, team.TeamId, TeamRole.Member);

        using var revoke = await _tenants.SendAsync(HttpMethod.Delete,
            $"/api/teams/invitations/{invitation.Id}", team.Owner, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent, await TenantHarness.DescribeAsync(revoke));
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_anonymous_preview_does_not_reveal_whether_the_address_has_an_account()
    {
        var team = await SeedTeamAsync();
        var existingEmail = $"existing-{Guid.NewGuid():N}@other-tenant.test";
        await _tenants.AccountAsync(email: existingEmail);

        var forExisting = await SeedInvitationAsync(team.Owner, team.TeamId, TeamRole.Viewer, existingEmail);
        var forNobody = await SeedInvitationAsync(team.Owner, team.TeamId, TeamRole.Viewer, $"nobody-{Guid.NewGuid():N}@other-tenant.test");

        var existingPreview = await PreviewAsync(forExisting.Token, userId: null);
        var nobodyPreview = await PreviewAsync(forNobody.Token, userId: null);

        existingPreview.GetProperty("accountExists").GetBoolean().ShouldBeFalse();
        nobodyPreview.GetProperty("accountExists").GetBoolean().ShouldBeFalse();
        PropertyNames(existingPreview).ShouldBe(PropertyNames(nobodyPreview));
        existingPreview.GetProperty("forSignedInAccount").GetBoolean().ShouldBeFalse();
        nobodyPreview.GetProperty("forSignedInAccount").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task A_signed_in_invitee_is_told_the_invitation_is_theirs()
    {
        var team = await SeedTeamAsync();
        var inviteeEmail = $"invitee-{Guid.NewGuid():N}@tenant.test";
        var invitee = await _tenants.AccountAsync(email: inviteeEmail);
        var bystander = await _tenants.AccountAsync();
        var invitation = await SeedInvitationAsync(team.Owner, team.TeamId, TeamRole.Member, inviteeEmail);

        var own = await PreviewAsync(invitation.Token, invitee);
        var other = await PreviewAsync(invitation.Token, bystander);
        var anonymous = await PreviewAsync(invitation.Token, userId: null);
        own.GetProperty("forSignedInAccount").GetBoolean().ShouldBeTrue();
        own.GetProperty("accountExists").GetBoolean().ShouldBeTrue();
        other.GetProperty("forSignedInAccount").GetBoolean().ShouldBeFalse();
        other.GetProperty("accountExists").GetBoolean().ShouldBeFalse();
        anonymous.GetProperty("forSignedInAccount").GetBoolean().ShouldBeFalse();
        anonymous.GetProperty("accountExists").GetBoolean().ShouldBeFalse();
    }

    private sealed record SeededTeam(Guid TeamId, Guid Owner, Guid Admin);
    private sealed record SentInvitation(Guid Id, string Token);

    private async Task<SeededTeam> SeedTeamAsync()
    {
        var owner = await _tenants.AccountAsync();
        var admin = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((owner, TeamRole.Owner), (admin, TeamRole.Admin));
        return new SeededTeam(teamId, owner, admin);
    }

    private async Task<SentInvitation> SeedInvitationAsync(Guid inviter, Guid teamId, TeamRole role, string? email = null)
    {
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var invitationId = Guid.NewGuid();
        await _tenants.DbAsync(async db =>
        {
            db.TeamInvitation.Add(new TeamInvitation
            {
                Id = invitationId,
                TeamId = teamId,
                Email = email ?? $"invitee-{Guid.NewGuid():N}@tenant.test",
                Role = role,
                TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                Status = InvitationStatus.Pending,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                InvitedByUserId = inviter,
                CreatedBy = SystemUsers.SeederId,
                LastModifiedBy = SystemUsers.SeederId,
            });
            return await db.SaveChangesAsync();
        });

        return new SentInvitation(invitationId, token);
    }

    private async Task<HttpStatusCode> PreviewStatusAsync(string token)
    {
        using var response = await _tenants.SendAsync(HttpMethod.Get, $"/api/invitations/{token}", userId: null, teamId: null);
        return response.StatusCode;
    }

    private async Task<JsonElement> PreviewAsync(string token, Guid? userId)
    {
        using var response = await _tenants.SendAsync(HttpMethod.Get, $"/api/invitations/{token}", userId, teamId: null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString();

    private static string[] PropertyNames(JsonElement element) => element.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
}
