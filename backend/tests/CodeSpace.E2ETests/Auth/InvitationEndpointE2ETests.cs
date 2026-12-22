using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Auth;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

/// <summary>
/// The invitation endpoints on the WIRE, through the real ASP.NET pipeline — routing, model binding,
/// the anonymous exemption from the global fallback policy, and the exception filter.
///
/// <para>The bug this pins: <c>AcceptInvitationCommand.Token</c> is supplied by the route and merged
/// by the controller, so the request body legitimately omits it. Declared as a non-nullable string it
/// became implicitly required under <c>[ApiController]</c>, and every acceptance was rejected by model
/// binding with <c>"The Token field is required."</c> — a 400 raised BEFORE the controller ran, so no
/// filter shaped it and the invitee saw a bare "Bad Request".</para>
///
/// <para>Nineteen integration tests covered this flow and every one of them passed, because they
/// dispatch the command through the mediator directly. Model binding is the one layer they skip, and
/// it is where the bug lived. Only the wire can catch it.</para>
///
/// <para>Tier: 🟢 High-fidelity — real app host, real Postgres, real pipeline.</para>
/// </summary>
[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class InvitationEndpointE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TaskLaunchApiFactory _factory;

    public InvitationEndpointE2ETests(TaskLaunchApiFactory factory) { _factory = factory; }

    [Fact(Skip = "Temporarily disabled while POST /api/invitations/{token}/accept is commented out.")]
    public async Task Accepting_over_http_creates_the_account_and_returns_a_session()
    {
        var (token, email) = await SeedInvitationAsync();

        var response = await AcceptAsync(token, "Wire Newcomer", asBrowser: true);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await DescribeAsync(response, "200 with a session"));

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("token").GetString().ShouldNotBeNullOrWhiteSpace("the invitee must land signed in, not at a login form");
        body.GetProperty("user").GetProperty("email").GetString().ShouldBe(email);

        // The browser lands signed in by the HttpOnly session cookie, carrying the same session the body hands an API client.
        var cookie = (response.Headers.TryGetValues("Set-Cookie", out var setCookies) ? setCookies : []).SingleOrDefault(c => c.StartsWith($"{SessionCookie.Name}=", StringComparison.Ordinal));
        cookie.ShouldNotBeNull("accepting an invitation mints a browser session, so it must hand the browser its cookie");
        cookie.ShouldStartWith($"{SessionCookie.Name}={body.GetProperty("token").GetString()};");
        cookie.ToLowerInvariant().ShouldContain("httponly");

        // The shipped page reads user.teams to pick which team to land in.
        body.GetProperty("user").GetProperty("teams").GetArrayLength().ShouldBeGreaterThanOrEqualTo(2, "the invited team plus the personal workspace acceptance creates");
    }

    [Fact(Skip = "Temporarily disabled while POST /api/invitations/{token}/accept is commented out.")]
    public async Task Accepting_without_the_csrf_header_returns_the_session_in_the_body_and_sets_no_cookie()
    {
        // The invite page that shipped before the cookie, running against an API that is already newer, sends no CSRF header
        // and signs out by emptying its own storage. A cookie it cannot clear would outlive the sign-out for a day.
        var (token, _) = await SeedInvitationAsync();

        var response = await AcceptAsync(token, "Older Page Newcomer", asBrowser: false);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await DescribeAsync(response, "200 with a session"));
        (response.Headers.TryGetValues("Set-Cookie", out var setCookies) ? setCookies : []).ShouldNotContain(c => c.StartsWith($"{SessionCookie.Name}=", StringComparison.Ordinal));
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString().ShouldNotBeNullOrWhiteSpace("the page reads its session from the body, as it always did");
    }

    [Fact(Skip = "Temporarily disabled while POST /api/invitations/{token}/accept is commented out.")]
    public async Task The_body_does_not_have_to_repeat_the_token_that_is_already_in_the_route()
    {
        // The regression itself, stated as the contract: a body of exactly what the client sends must
        // not be rejected for omitting a field the URL already carries.
        var (token, _) = await SeedInvitationAsync();

        var response = await _factory.CreateClient().PostAsJsonAsync($"/api/invitations/{token}/accept", new { name = "No Token In Body", password = "correct-horse-battery" });

        response.StatusCode.ShouldNotBe(HttpStatusCode.BadRequest, await DescribeAsync(response, "anything but a model-binding rejection"));
    }

    [Fact]
    public async Task Previewing_needs_no_session()
    {
        // Anonymous by design: the person holding the link has no account. If the global fallback policy
        // ever stops being exempted here, this endpoint 401s and the page bounces them to sign in for an
        // account they do not have.
        var (token, email) = await SeedInvitationAsync();

        var response = await _factory.CreateClient().GetAsync($"/api/invitations/{token}");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await DescribeAsync(response, "200 without any Authorization header"));

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("email").GetString().ShouldBe(email);
        body.GetProperty("teamName").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_token_that_resolves_to_nothing_is_a_shaped_404_the_page_can_render()
    {
        // Not a masked 500 and not a bare framework 400: the page renders its own terminal state from
        // this, so it has to arrive with the envelope every other failure uses.
        var response = await _factory.CreateClient().GetAsync("/api/invitations/not-a-real-token");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, await DescribeAsync(response, "404"));

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("code").GetString().ShouldBe("invitation_not_usable");
        body.GetProperty("message").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact(Skip = "Temporarily disabled while POST /api/teams/invitations is commented out.")]
    public async Task Inviting_without_a_session_is_refused()
    {
        // Only the two token-bearing surfaces are anonymous. The management side must still be behind
        // the fallback policy — an open invite endpoint would let anyone add themselves to any team.
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/teams/invitations", new { email = "nobody@test.local", role = "Member" });

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await DescribeAsync(response, "401"));
    }

    /// <summary>
    /// Two bodies, not every malformed shape (the integration tier walks those): the invitation endpoints share one
    /// anonymous budget of <c>AnonymousRateLimitExtension.PermitsPerWindow</c> per minute, and every test in this class
    /// spends from it.
    /// </summary>
    [Theory(Skip = "Temporarily disabled while POST /api/invitations/{token}/accept is commented out.")]
    [InlineData("x", "x")]
    [InlineData("probe@elsewhere", "correct-horse-battery")]
    public async Task A_malformed_accept_answers_the_same_whether_or_not_the_address_has_an_account(string name, string password)
    {
        // Any account can open a workspace and invite an address of its choosing. An accept whose body could never
        // create an account used to answer 401 invitation_requires_sign_in where the address had an account and 400
        // where it had none — whether an address is registered, read off without side effects.
        var tenants = new TenantHarness(_factory);
        var registered = $"registered-{Guid.NewGuid():N}@other-corp.test";
        await tenants.AccountAsync(email: registered);

        var (atRegistered, _) = await SeedInvitationAsync(registered);
        var (atUnregistered, unregistered) = await SeedInvitationAsync();

        var registeredAnswer = await _factory.CreateClient().PostAsJsonAsync($"/api/invitations/{atRegistered}/accept", new { name, password });
        var unregisteredAnswer = await _factory.CreateClient().PostAsJsonAsync($"/api/invitations/{atUnregistered}/accept", new { name, password });

        var registeredBody = await registeredAnswer.Content.ReadAsStringAsync();
        var unregisteredBody = await unregisteredAnswer.Content.ReadAsStringAsync();

        unregisteredAnswer.StatusCode.ShouldBe(HttpStatusCode.BadRequest, unregisteredBody);
        registeredAnswer.StatusCode.ShouldBe(unregisteredAnswer.StatusCode, $"the status must not depend on whether the address has an account — registered: {registeredBody} | unregistered: {unregisteredBody}");
        Field(registeredBody, "code").ShouldBe(Field(unregisteredBody, "code"), "nor may the code");
        Field(registeredBody, "message").ShouldBe(Field(unregisteredBody, "message"), "nor may the message");
        (await tenants.DbAsync(db => db.User.CountAsync(u => u.Email == unregistered))).ShouldBe(0, "nothing was created");
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>Accepts as the SPA does (with the CSRF header it sends on every request) or as a client that predates the cookie does (without).</summary>
    private async Task<HttpResponseMessage> AcceptAsync(string token, string name, bool asBrowser)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invitations/{token}/accept") { Content = JsonContent.Create(new { name, password = "correct-horse-battery" }) };

        if (asBrowser) request.Headers.Add(SessionCookie.CsrfHeader, "1");

        return await _factory.CreateClient().SendAsync(request);
    }

    /// <summary>
    /// Seeds a pending invitation straight to the row, hashing the token the same way the service does.
    /// Going through the create endpoint would need a signed-in member with members.manage, which is a
    /// different thing to test and would make a failure here ambiguous.
    /// </summary>
    private async Task<(string Token, string Email)> SeedInvitationAsync(string? invitee = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var owner = new User { Id = Guid.NewGuid(), Email = $"inviter-{suffix}@test.local", Name = "Inviter", CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId };
        var team = new Team { Id = Guid.NewGuid(), Slug = $"wire-{suffix}", Name = "Wire Team", CreatedBy = SystemUsers.SeederId, LastModifiedBy = SystemUsers.SeederId };

        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var email = invitee ?? $"invitee-{suffix}@test.local";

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
            LastModifiedBy = SystemUsers.SeederId
        });

        await db.SaveChangesAsync();

        return (token, email);
    }

    private static string? Field(string body, string name) => JsonDocument.Parse(body).RootElement.GetProperty(name).GetString();

    private static async Task<string> DescribeAsync(HttpResponseMessage response, string expectation) =>
        $"expected {expectation}; got {(int)response.StatusCode}; body: {await response.Content.ReadAsStringAsync()}";
}
