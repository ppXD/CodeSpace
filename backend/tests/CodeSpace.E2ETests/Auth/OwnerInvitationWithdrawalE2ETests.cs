using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class OwnerInvitationWithdrawalE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TenantHarness _tenants;

    public OwnerInvitationWithdrawalE2ETests(TaskLaunchApiFactory factory) { _tenants = new TenantHarness(factory); }

    [Fact]
    public async Task A_co_owner_can_revoke_another_owners_owner_invitation()
    {
        var team = await SeedTeamAsync();
        var coOwner = await _tenants.AccountAsync();
        await _tenants.AddMemberAsync(team.TeamId, coOwner, TeamRole.Owner);
        var invitation = await SeedInvitationAsync(team.Owner, team.TeamId);

        using var revoke = await ManageAsync(invitation.Id, coOwner, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent, await TenantHarness.DescribeAsync(revoke));
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owner_invitation_stays_revocable_after_its_sender_leaves(bool byInstanceAdmin)
    {
        var team = await SeedTeamAsync();
        var coOwner = await _tenants.AccountAsync();
        await _tenants.AddMemberAsync(team.TeamId, coOwner, TeamRole.Owner);
        var invitation = await SeedInvitationAsync(team.Owner, team.TeamId);

        using var leave = await _tenants.SendAsync(HttpMethod.Post, "/api/teams/members/leave", team.Owner, team.TeamId);
        leave.IsSuccessStatusCode.ShouldBeTrue(await TenantHarness.DescribeAsync(leave));

        var actor = byInstanceAdmin ? await InstanceAdminAsync() : coOwner;
        using var revoke = await ManageAsync(invitation.Id, actor, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent, await TenantHarness.DescribeAsync(revoke));
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_transfer_the_new_owner_or_demoted_sender_can_revoke_the_invitation(bool bySender)
    {
        var team = await SeedTeamAsync();
        var successor = await _tenants.AccountAsync();
        await _tenants.AddMemberAsync(team.TeamId, successor, TeamRole.Member);
        var invitation = await SeedInvitationAsync(team.Owner, team.TeamId);

        using var transfer = await _tenants.SendAsync(HttpMethod.Post, "/api/teams/transfer-ownership", team.Owner, team.TeamId, new { toUserId = successor });
        transfer.IsSuccessStatusCode.ShouldBeTrue(await TenantHarness.DescribeAsync(transfer));

        using var revoke = await ManageAsync(invitation.Id, bySender ? team.Owner : successor, team.TeamId);

        revoke.StatusCode.ShouldBe(HttpStatusCode.NoContent, await TenantHarness.DescribeAsync(revoke));
        (await PreviewStatusAsync(invitation.Token)).ShouldBe(HttpStatusCode.NotFound);
    }

    private sealed record SeededTeam(Guid TeamId, Guid Owner);
    private sealed record SentInvitation(Guid Id, string Token);

    private async Task<SeededTeam> SeedTeamAsync()
    {
        var owner = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((owner, TeamRole.Owner));
        return new SeededTeam(teamId, owner);
    }

    private async Task<SentInvitation> SeedInvitationAsync(Guid inviter, Guid teamId)
    {
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var invitationId = Guid.NewGuid();
        await _tenants.DbAsync(async db =>
        {
            db.TeamInvitation.Add(new TeamInvitation
            {
                Id = invitationId,
                TeamId = teamId,
                Email = $"invitee-{Guid.NewGuid():N}@tenant.test",
                Role = TeamRole.Owner,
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

    private Task<HttpResponseMessage> ManageAsync(Guid invitationId, Guid actor, Guid teamId) =>
        _tenants.SendAsync(HttpMethod.Delete, $"/api/teams/invitations/{invitationId}", actor, teamId);

    private async Task<Guid> InstanceAdminAsync()
    {
        var admin = await _tenants.AccountAsync();
        await _tenants.MakeGlobalAdminAsync(admin);
        return admin;
    }

    private async Task<HttpStatusCode> PreviewStatusAsync(string token)
    {
        using var response = await _tenants.SendAsync(HttpMethod.Get, $"/api/invitations/{token}", userId: null, teamId: null);
        return response.StatusCode;
    }
}
