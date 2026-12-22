using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeSpace.E2ETests.Infrastructure;
using Shouldly;

namespace CodeSpace.E2ETests.Auth;

[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class SignInIdentifierE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private const string VictimPassword = "victim-password-123";
    private const string AttackerPassword = "attacker-password-123";
    private readonly TenantHarness _tenants;

    public SignInIdentifierE2ETests(TaskLaunchApiFactory factory) { _tenants = new TenantHarness(factory); }

    [Fact]
    public async Task Account_creation_and_invitation_routes_are_unavailable()
    {
        var owner = await _tenants.AccountAsync();
        var workspace = await _tenants.TeamAsync((owner, CodeSpace.Messages.Enums.TeamRole.Owner));
        using var invite = await _tenants.SendAsync(HttpMethod.Post, "/api/teams/invitations", owner, workspace,
            new { email = $"new-{Guid.NewGuid():N}@test.local", role = "Member" });
        using var accept = await _tenants.Client().PostAsJsonAsync($"/api/invitations/{Guid.NewGuid():N}/accept",
            new { name = "New account", password = AttackerPassword });

        invite.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        accept.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_address_resolves_to_its_own_account_even_when_an_earlier_account_is_named_with_it()
    {
        var victimEmail = await SeedVictimAsync();
        await _tenants.AccountAsync(name: victimEmail, password: AttackerPassword, id: Guid.Parse("00000000-0000-0000-0000-0000000000a1"));

        var victim = await SignInAsync(victimEmail.ToUpperInvariant(), VictimPassword);
        var shadow = await SignInAsync(victimEmail, AttackerPassword);

        victim.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(victim));
        (await SignedInEmailAsync(victim)).ShouldBe(victimEmail);
        shadow.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_display_name_two_accounts_share_signs_in_neither()
    {
        var shared = $"Shared {Guid.NewGuid():N}";
        var firstEmail = $"first-{Guid.NewGuid():N}@tenant.test";
        await _tenants.AccountAsync(email: firstEmail, name: shared, password: VictimPassword);
        await _tenants.AccountAsync(name: shared, password: AttackerPassword);

        var first = await SignInAsync(shared, VictimPassword);
        var second = await SignInAsync(shared, AttackerPassword);

        first.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        firstBody.GetProperty("code").GetString().ShouldBe("sign_in_name_ambiguous");
        firstBody.GetProperty("message").GetString()!.ShouldContain("email");
        (await CodeOfAsync(second)).ShouldBe("sign_in_name_ambiguous");
        (await CodeOfAsync(await SignInAsync(shared, "not-either-password"))).ShouldBe("invalid_credentials");
        (await SignInAsync(firstEmail, VictimPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_display_name_only_one_account_carries_still_signs_in()
    {
        var name = $"Solo {Guid.NewGuid():N}";
        await SeedVictimAsync(name);
        var response = await SignInAsync(name.ToLowerInvariant(), VictimPassword);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
    }

    [Fact]
    public async Task A_display_name_wins_over_an_at_less_address_an_earlier_version_let_in()
    {
        var victimName = $"victimname{Guid.NewGuid():N}";
        var victimEmail = await SeedVictimAsync(victimName);
        await _tenants.AccountAsync(email: victimName, password: AttackerPassword);

        var victim = await SignInAsync(victimName, VictimPassword);
        var shadow = await SignInAsync(victimName, AttackerPassword);

        victim.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(victim));
        (await SignedInEmailAsync(victim)).ShouldBe(victimEmail);
        shadow.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_at_less_address_with_no_display_name_claim_still_signs_its_account_in()
    {
        var legacyAddress = $"legacy-{Guid.NewGuid():N}";
        await _tenants.AccountAsync(email: legacyAddress, password: VictimPassword);

        var response = await SignInAsync(legacyAddress, VictimPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(response));
        (await SignedInEmailAsync(response)).ShouldBe(legacyAddress);
    }

    [Fact]
    public async Task An_identifier_with_an_at_sign_never_resolves_a_display_name()
    {
        var addressShapedName = $"someone-{Guid.NewGuid():N}@nowhere.test";
        await _tenants.AccountAsync(name: addressShapedName, password: AttackerPassword);

        (await SignInAsync(addressShapedName, AttackerPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<string> SeedVictimAsync(string? name = null)
    {
        var email = $"victim-{Guid.NewGuid():N}@other-corp.test";
        await _tenants.AccountAsync(email: email, name: name, password: VictimPassword);
        return email;
    }

    private async Task<HttpResponseMessage> SignInAsync(string identifier, string password) =>
        await _tenants.Client().PostAsJsonAsync("/api/auth/sign-in", new { name = identifier, password });

    private static async Task<string?> SignedInEmailAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("user").GetProperty("email").GetString();

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString();
}
