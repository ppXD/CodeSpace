using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

/// <summary>
/// Creates a workspace over the real HTTP pipeline and verifies that invitation routes are unavailable.
/// </summary>
[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class OpenAWorkspaceAndFillItE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TaskLaunchApiFactory _factory;

    public OpenAWorkspaceAndFillItE2ETests(TaskLaunchApiFactory factory) { _factory = factory; }

    [Fact]
    public async Task Someone_with_the_workspace_grant_can_open_a_workspace_but_invitation_routes_are_closed()
    {
        var creator = await SeedGrantedAccountAsync();

        // ── Opens it ──────────────────────────────────────────────────────────────
        var created = await PostAsync(creator, "/api/teams", new { name = "Design Guild" });
        created.StatusCode.ShouldBe(HttpStatusCode.OK, await DescribeAsync(created, "200 from POST /api/teams"));

        var team = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var teamId = team.GetProperty("id").GetGuid();

        team.GetProperty("slug").GetString().ShouldBe("design-guild");

        // The created membership is projected with the capability this role would need to manage members.
        var mine = (await MeTeamsAsync(creator)).Single(t => t.GetProperty("id").GetGuid() == teamId);

        mine.GetProperty("role").GetString().ShouldBe(nameof(TeamRole.Owner));
        Permissions(mine).ShouldContain(TeamPermissions.MembersManage);

        var invited = await PostAsync(creator, "/api/teams/invitations", new { email = "maya@guild.test", role = nameof(TeamRole.Admin) }, teamId);
        invited.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var accept = await _factory.CreateClient().PostAsJsonAsync($"/api/invitations/{Guid.NewGuid():N}/accept", new { name = "Maya", password = "correct-horse-battery" });
        accept.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ─── Drivers ────────────────────────────────────────────────────────────────

    private async Task<HttpResponseMessage> PostAsync(Guid userId, string path, object body, Guid? teamId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };

        await AuthenticateAsync(request, userId, teamId);

        return await _factory.CreateClient().SendAsync(request);
    }

    private async Task<HttpResponseMessage> GetAsync(Guid userId, string path, Guid? teamId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);

        await AuthenticateAsync(request, userId, teamId);

        return await _factory.CreateClient().SendAsync(request);
    }

    private async Task AuthenticateAsync(HttpRequestMessage request, Guid userId, Guid? teamId)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TestToken.ForAsync(_factory, userId));

        if (teamId != null) request.Headers.Add(HeaderCurrentTeam.HeaderName, teamId.Value.ToString());
    }

    private async Task<IReadOnlyList<JsonElement>> MeTeamsAsync(Guid userId)
    {
        var response = await GetAsync(userId, "/api/users/me");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await DescribeAsync(response, "200 from /api/users/me"));

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("teams").EnumerateArray().ToList();
    }

    private static IReadOnlyList<string> Permissions(JsonElement team) =>
        team.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToList();

    /// <summary>An account holding <c>teams.create</c> by an individual grant — no Admin role, so the
    /// role's blanket bypass cannot be what carries the request through.</summary>
    private async Task<Guid> SeedGrantedAccountAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"founder-{Guid.NewGuid():N}@test.local",
            Name = "Founder",
            SecurityStamp = TestToken.SeedStamp,
            CreatedBy = SystemUsers.SeederId,
            LastModifiedBy = SystemUsers.SeederId,
        };

        var permissionId = await db.Permission.AsNoTracking().Where(p => p.Name == Messages.Constants.Permissions.TeamsCreate).Select(p => p.Id).SingleAsync();

        db.User.Add(user);
        db.UserPermission.Add(new UserPermission { Id = Guid.NewGuid(), UserId = user.Id, PermissionId = permissionId, CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId });

        await db.SaveChangesAsync();

        return user.Id;
    }

    private static async Task<string> DescribeAsync(HttpResponseMessage response, string expectation) =>
        $"expected {expectation}; got {(int)response.StatusCode}; body: {await response.Content.ReadAsStringAsync()}";
}
