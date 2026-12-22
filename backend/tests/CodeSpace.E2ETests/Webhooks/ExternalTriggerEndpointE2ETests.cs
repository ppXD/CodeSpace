using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Webhooks;

[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class ExternalTriggerEndpointE2ETests(WebhookApiFactory factory) : IClassFixture<WebhookApiFactory>
{
    private sealed record Seed(Guid UserId, Guid TeamId, Guid WorkflowId, Guid TriggerId, string Key);

    [Fact]
    public async Task Metadata_lists_only_public_live_fields_and_allows_viewers()
    {
        var seed = await SeedAsync();
        var harness = new TenantHarness(factory);
        var viewer = await harness.AccountAsync();
        await harness.AddMemberAsync(seed.TeamId, viewer, TeamRole.Viewer);
        using var response = await harness.SendAsync(HttpMethod.Get,
            $"/api/workflows/external-triggers?workflowId={seed.WorkflowId}", viewer, seed.TeamId);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.EnumerateObject().Select(p => p.Name).ShouldBe(new[] { "triggers" });
        var trigger = payload.GetProperty("triggers").EnumerateArray().ShouldHaveSingleItem();
        trigger.EnumerateObject().Select(p => p.Name).Order().ShouldBe(new[] { "id", "nodeId", "workflowId" });
        trigger.GetProperty("id").GetGuid().ShouldBe(seed.TriggerId);
        trigger.GetProperty("workflowId").GetGuid().ShouldBe(seed.WorkflowId);
        trigger.GetProperty("nodeId").GetString().ShouldBe("trigger");
    }

    [Fact]
    public async Task Metadata_returns_404_for_a_missing_workflow_and_401_for_anonymous_callers()
    {
        var seed = await SeedAsync();
        var harness = new TenantHarness(factory);
        using var missing = await harness.SendAsync(HttpMethod.Get,
            $"/api/workflows/external-triggers?workflowId={Guid.NewGuid()}", seed.UserId, seed.TeamId);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var anonymous = await harness.Client().GetAsync($"/api/workflows/external-triggers?workflowId={seed.WorkflowId}");
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Metadata_returns_an_empty_list_when_the_workflow_has_no_live_trigger()
    {
        var seed = await SeedAsync();
        var harness = new TenantHarness(factory);
        await harness.DbAsync(db => db.WorkflowExternalTrigger.Where(t => t.WorkflowId == seed.WorkflowId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedDate, DateTimeOffset.UtcNow)));
        using var response = await harness.SendAsync(HttpMethod.Get,
            $"/api/workflows/external-triggers?workflowId={seed.WorkflowId}", seed.UserId, seed.TeamId);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("triggers").EnumerateArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task External_trigger_ingress_is_not_registered_even_for_a_valid_key()
    {
        var seed = await SeedAsync();
        var harness = new TenantHarness(factory);

        using var anonymous = await harness.Client().PostAsync($"/api/ext/{seed.TriggerId}/run", JsonContent.Create(new { service = "a" }));
        using var keyed = await PostWithKeyAsync($"/api/ext/{seed.TriggerId}/run", seed.Key);

        anonymous.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        keyed.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await harness.DbAsync(db => db.WorkflowRunRequest.CountAsync(r => r.WorkflowId == seed.WorkflowId))).ShouldBe(0);
        (await harness.DbAsync(db => db.WorkflowRun.CountAsync(r => r.WorkflowId == seed.WorkflowId))).ShouldBe(0);
    }

    [Fact]
    public async Task External_trigger_key_reveal_and_rotation_routes_are_not_registered()
    {
        var seed = await SeedAsync();
        var harness = new TenantHarness(factory);
        using var reveal = await harness.SendAsync(HttpMethod.Get,
            $"/api/workflows/external-triggers/{seed.TriggerId}/key", seed.UserId, seed.TeamId);
        using var rotate = await harness.SendAsync(HttpMethod.Post,
            $"/api/workflows/external-triggers/{seed.TriggerId}/rotate-key", seed.UserId, seed.TeamId);
        using var anonymousReveal = await harness.Client().GetAsync($"/api/workflows/external-triggers/{seed.TriggerId}/key");

        reveal.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        rotate.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        anonymousReveal.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>().WorkflowExternalTrigger
            .AsNoTracking().SingleAsync(t => t.Id == seed.TriggerId);
        scope.ServiceProvider.GetRequiredService<ExternalTriggerKeySealer>().Open(row.KeyCiphertext).ShouldBe(seed.Key);
    }

    private async Task<HttpResponseMessage> PostWithKeyAsync(string url, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(new { service = "a" }) };
        request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        return await new TenantHarness(factory).Client().SendAsync(request);
    }

    private async Task<Seed> SeedAsync()
    {
        var harness = new TenantHarness(factory);
        var userId = await harness.AccountAsync();
        var teamId = await harness.TeamAsync((userId, TeamRole.Owner));
        var slug = "alerts-" + Guid.NewGuid().ToString("N");
        var config = new { slug, inputSchema = new { type = "object", properties = new { service = new { type = "string" } }, required = new[] { "service" } } };
        using var response = await harness.SendAsync(HttpMethod.Post, "/api/workflows", userId, teamId, new
        {
            name = slug, enabled = true,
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
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var workflowId = payload.GetProperty("id").GetGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
        var row = await db.WorkflowExternalTrigger.AsNoTracking().SingleAsync(t => t.WorkflowId == workflowId && t.TeamId == teamId && t.DeletedDate == null);
        var key = scope.ServiceProvider.GetRequiredService<ExternalTriggerKeySealer>().Open(row.KeyCiphertext);
        return new(userId, teamId, workflowId, row.Id, key);
    }
}
