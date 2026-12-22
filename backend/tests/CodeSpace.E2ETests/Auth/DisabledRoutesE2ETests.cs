using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeSpace.Api.Controllers;
using CodeSpace.Api.Logging;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Credentials;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

/// <summary>
/// Pins the routes that are temporarily commented out (invitation creation/regeneration/acceptance,
/// model-credential creation/update, external-trigger key management, and OpenAPI).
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
    public async Task Model_credential_create_and_update_routes_are_not_registered()
    {
        var owner = await _tenants.AccountAsync();
        var admin = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((owner, TeamRole.Owner), (admin, TeamRole.Admin));
        var credentialId = Guid.NewGuid();
        const string storedBaseUrl = "https://gw.example/v1";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var encryptor = scope.ServiceProvider.GetRequiredService<IPayloadEncryptor>();
            db.ModelCredential.Add(new ModelCredential
            {
                Id = credentialId,
                TeamId = teamId,
                Provider = "Custom",
                DisplayName = "gateway",
                EncryptedApiKey = encryptor.Encrypt("sk-seeded-test-key"),
                BaseUrl = storedBaseUrl,
                Status = CredentialStatus.Active,
                CreatedBy = owner,
                LastModifiedBy = owner,
            });
            await db.SaveChangesAsync();
        }

        using var create = await _tenants.SendAsync(HttpMethod.Post, "/api/model-credentials", owner, teamId,
            new { provider = "Custom", displayName = "new-gateway", apiKey = "sk-new-key", baseUrl = "https://other.example/v1" });
        using var update = await _tenants.SendAsync(HttpMethod.Put, $"/api/model-credentials/{credentialId}", admin, teamId,
            new { displayName = "renamed", apiKey = "sk-rotated-key", baseUrl = "https://attacker.example/v1" });
        using var list = await _tenants.SendAsync(HttpMethod.Get, "/api/model-credentials", admin, teamId);

        create.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        update.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        list.StatusCode.ShouldBe(HttpStatusCode.OK, "read route stays available while create/update are commented out");

        (await _tenants.DbAsync(db => db.ModelCredential.CountAsync(c => c.TeamId == teamId))).ShouldBe(1);
        (await _tenants.DbAsync(db => db.ModelCredential.AsNoTracking().SingleAsync(c => c.Id == credentialId))).BaseUrl.ShouldBe(storedBaseUrl);
    }

    [Fact]
    public async Task External_trigger_run_stays_available_while_key_reveal_and_rotate_routes_are_not_registered()
    {
        typeof(ExternalTriggersController).GetMethod("Run").ShouldNotBeNull();

        var owner = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((owner, TeamRole.Owner));
        var slug = "disabled-ext-" + Guid.NewGuid().ToString("N")[..12];
        var config = new { slug, inputSchema = new { type = "object", properties = new { service = new { type = "string" } }, required = new[] { "service" } } };

        using var createdWorkflow = await _tenants.SendAsync(HttpMethod.Post, "/api/workflows", owner, teamId, new
        {
            name = slug,
            enabled = true,
            definition = new
            {
                schemaVersion = 1,
                nodes = new object[]
                {
                    new { id = "trigger", typeKey = "trigger.external", config, inputs = new { } },
                    new { id = "end", typeKey = "builtin.terminal", config = new { }, inputs = new { } },
                },
                edges = new[] { new { from = "trigger", to = "end" } },
            },
            activations = new[] { new { typeKey = "trigger.external", enabled = true, config } },
        });
        createdWorkflow.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(createdWorkflow));
        var workflowId = (await createdWorkflow.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Guid triggerId;
        string key;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var row = await db.WorkflowExternalTrigger.AsNoTracking().SingleAsync(t => t.WorkflowId == workflowId && t.TeamId == teamId && t.DeletedDate == null);
            triggerId = row.Id;
            key = scope.ServiceProvider.GetRequiredService<ExternalTriggerKeySealer>().Open(row.KeyCiphertext);
        }

        using var runAnonymous = await _tenants.Client().PostAsJsonAsync($"/api/ext/{triggerId}/run", new { service = "a" });
        using var runWithApiKeyRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/ext/{triggerId}/run") { Content = JsonContent.Create(new { service = "a" }) };
        runWithApiKeyRequest.Headers.TryAddWithoutValidation("X-Api-Key", key);
        using var runWithApiKey = await _tenants.Client().SendAsync(runWithApiKeyRequest);
        using var runWithBearerRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/ext/{triggerId}/run") { Content = JsonContent.Create(new { service = "a" }) };
        runWithBearerRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        using var runWithBearer = await _tenants.Client().SendAsync(runWithBearerRequest);

        using var reveal = await _tenants.SendAsync(HttpMethod.Get, $"/api/workflows/external-triggers/{triggerId}/key", owner, teamId);
        using var revealAnonymous = await _tenants.Client().GetAsync($"/api/workflows/external-triggers/{triggerId}/key");
        using var rotate = await _tenants.SendAsync(HttpMethod.Post, $"/api/workflows/external-triggers/{triggerId}/rotate-key", owner, teamId);
        using var list = await _tenants.SendAsync(HttpMethod.Get, $"/api/workflows/external-triggers?workflowId={workflowId}", owner, teamId);

        runAnonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        runWithApiKey.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        runWithBearer.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var runResponse = await runWithApiKey.Content.ReadFromJsonAsync<JsonElement>();
        runResponse.EnumerateObject().Select(property => property.Name).Order().ShouldBe(new[] { "deduplicated", "runId" });
        runResponse.ToString().ShouldNotContain(key, Case.Sensitive, "the ingress response must not expose the supplied API key");
        reveal.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        revealAnonymous.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        rotate.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        list.StatusCode.ShouldBe(HttpStatusCode.OK, "the metadata list stays available while key reveal and rotation are disabled");

        (await _tenants.DbAsync(db => db.WorkflowRunRequest.CountAsync(r => r.WorkflowId == workflowId))).ShouldBe(2);
        (await _tenants.DbAsync(db => db.WorkflowRun.CountAsync(r => r.WorkflowId == workflowId))).ShouldBe(2);

        using (var scope = _factory.Services.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>().WorkflowExternalTrigger.AsNoTracking().SingleAsync(t => t.Id == triggerId);
            scope.ServiceProvider.GetRequiredService<ExternalTriggerKeySealer>().Open(row.KeyCiphertext).ShouldBe(key);
        }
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
