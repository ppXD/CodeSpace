using System.Net;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Auth;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class InvitationEndpointE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TaskLaunchApiFactory _factory;

    public InvitationEndpointE2ETests(TaskLaunchApiFactory factory) { _factory = factory; }

    [Fact]
    public async Task Previewing_a_seeded_invitation_needs_no_session()
    {
        var (token, email) = await SeedInvitationAsync();

        using var response = await _factory.CreateClient().GetAsync($"/api/invitations/{token}");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("email").GetString().ShouldBe(email);
        body.GetProperty("teamName").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Invitation_accept_route_is_not_registered()
    {
        using var response = await _factory.CreateClient().PostAsync(
            $"/api/invitations/{Guid.NewGuid():N}/accept", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invitation_create_and_regenerate_routes_are_not_registered()
    {
        var client = _factory.CreateClient();
        using var create = await client.PostAsync("/api/teams/invitations",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        using var regenerate = await client.PostAsync($"/api/teams/invitations/{Guid.NewGuid()}/regenerate",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        create.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        regenerate.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_token_that_resolves_to_nothing_is_a_shaped_404()
    {
        using var response = await _factory.CreateClient().GetAsync("/api/invitations/not-a-real-token");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("code").GetString().ShouldBe("invitation_not_usable");
    }

    private async Task<(string Token, string Email)> SeedInvitationAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var owner = new User { Id = Guid.NewGuid(), Email = $"inviter-{suffix}@test.local", Name = "Inviter", CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId };
        var team = new Team { Id = Guid.NewGuid(), Slug = $"wire-{suffix}", Name = "Wire Team", CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId };
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var email = $"invitee-{suffix}@test.local";

        db.User.Add(owner);
        db.Team.Add(team);
        db.TeamMembership.Add(new TeamMembership { Id = Guid.NewGuid(), TeamId = team.Id, UserId = owner.Id, Role = TeamRole.Owner, CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId });
        db.TeamInvitation.Add(new TeamInvitation
        {
            Id = Guid.NewGuid(),
            TeamId = team.Id,
            Email = email,
            Role = TeamRole.Member,
            TokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))),
            Status = InvitationStatus.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            InvitedByUserId = owner.Id,
            CreatedBy = SystemUsers.SeederId,
            LastModifiedBy = SystemUsers.SeederId,
        });
        await db.SaveChangesAsync();

        return (token, email);
    }
}
