using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CodeSpace.Api.Logging;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

/// <summary>
/// Checks that invitation creation, regeneration, acceptance and OpenAPI remain disabled.
/// Delete this file and remove the matching <c>Skip</c> markers when those routes are re-enabled.
/// </summary>
[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class DisabledRoutesE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TaskLaunchApiFactory _factory;
    private readonly TenantHarness _tenants;

    public DisabledRoutesE2ETests(TaskLaunchApiFactory factory)
    {
        _factory = factory;
        _tenants = new TenantHarness(factory);
    }

    [Fact]
    public void OpenApi_and_swagger_routes_are_not_registered()
    {
        var routes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(route => route != null
                && (route.Contains("openapi", StringComparison.OrdinalIgnoreCase)
                    || route.Contains("swagger", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        routes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Invitation_create_regenerate_and_accept_routes_are_not_registered()
    {
        var owner = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((owner, TeamRole.Owner));
        var inviteeEmail = $"invitee-{Guid.NewGuid():N}@tenant.test";
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var invitationId = Guid.NewGuid();

        await _tenants.DbAsync(async db =>
        {
            db.TeamInvitation.Add(new TeamInvitation
            {
                Id = invitationId,
                TeamId = teamId,
                Email = inviteeEmail,
                Role = TeamRole.Member,
                TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                Status = InvitationStatus.Pending,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                InvitedByUserId = owner,
                CreatedBy = SystemUsers.SeederId,
                LastModifiedBy = SystemUsers.SeederId,
            });
            return await db.SaveChangesAsync();
        });

        using var createAuthenticated = await _tenants.SendAsync(HttpMethod.Post, "/api/teams/invitations", owner, teamId,
            new { email = $"another-{Guid.NewGuid():N}@tenant.test", role = nameof(TeamRole.Member) });
        using var createAnonymous = await _tenants.Client().PostAsJsonAsync("/api/teams/invitations",
            new { email = $"anon-{Guid.NewGuid():N}@tenant.test", role = nameof(TeamRole.Member) });
        using var regenerate = await _tenants.SendAsync(HttpMethod.Post, $"/api/teams/invitations/{invitationId}/regenerate", owner, teamId);
        using var acceptAnonymous = await _tenants.Client().PostAsJsonAsync($"/api/invitations/{token}/accept",
            new { name = "Newcomer", password = "correct-horse-battery" });
        using var acceptAuthenticated = await _tenants.SendAsync(HttpMethod.Post, $"/api/invitations/{token}/accept", owner, teamId: null, new { });
        using var preview = await _tenants.Client().GetAsync($"/api/invitations/{token}");

        createAuthenticated.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        createAnonymous.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        regenerate.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        acceptAnonymous.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        acceptAuthenticated.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        preview.StatusCode.ShouldBe(HttpStatusCode.OK, "preview stays available while create/regenerate/accept are commented out");

        (await _tenants.DbAsync(db => db.TeamInvitation.CountAsync(i => i.TeamId == teamId))).ShouldBe(1);
        (await _tenants.DbAsync(db => db.User.CountAsync(u => u.Email == inviteeEmail))).ShouldBe(0);
    }

    [Fact]
    public void Active_credential_bearing_routes_remain_redacted_in_bearer_route_logging()
    {
        var routes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var credentialShaped = routes.Where(r => r.RoutePattern.Parameters.Any(p =>
            p.Name.Contains("token", StringComparison.OrdinalIgnoreCase)
            || p.Name.Contains("secret", StringComparison.OrdinalIgnoreCase))).ToList();
        var templates = credentialShaped.Select(r => r.RoutePattern.RawText).ToList();

        templates.ShouldContain("api/invitations/{token}");
        templates.ShouldNotContain("api/invitations/{token}/accept");
        templates.ShouldContain("api/auth/reset-password/{token}");
        templates.ShouldContain("api/workflows/callbacks/{token:length(32)}");

        foreach (var route in credentialShaped)
            route.RoutePattern.Parameters.ShouldContain(
                p => BearerRouteLogging.BearerParameters.Contains(p.Name),
                $"{route.RoutePattern.RawText} binds a credential-looking parameter the log redaction does not key on; name it 'token' or add its name to BearerRouteLogging.BearerParameters");
    }
}
