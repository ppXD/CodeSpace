using Autofac;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;

namespace CodeSpace.IntegrationTests.Workflows;

internal static class AgentInstanceSeed
{
    public static async Task<AgentInstance> CreateAsync(PostgresFixture fixture, Guid teamId, Guid userId,
        string host = AgentHostTypes.Client)
    {
        using var scope = fixture.BeginScopeAs(userId, teamId);
        var db = scope.Resolve<CodeSpaceDbContext>();
        var client = host == AgentHostTypes.Client;
        var instance = new AgentInstance
        {
            Id = Guid.NewGuid(), TeamId = teamId, OwnerUserId = client ? userId : null,
            AgentHostType = host, Harness = "codex-cli", DriverKey = "codex", Os = client ? "linux" : null,
            HostAppId = client ? "codex" : null, HostAppName = client ? "Codex" : null,
            DisplayName = client ? null : "Cloud", BindingKey = Guid.NewGuid().ToString("N"), AutoAcceptEnabled = client
        };
        db.AgentInstance.Add(instance);
        await db.SaveChangesAsync();
        return instance;
    }

    public static async Task<AuthenticatedAgentInstance> ClientAsync(PostgresFixture fixture, Guid teamId, Guid userId)
    {
        var i = await CreateAsync(fixture, teamId, userId);
        return new(i.Id, i.TeamId, userId, i.AgentHostType, i.Harness, i.DriverKey, i.Os!, i.Model,
            i.LifecycleStatus, i.AutoAcceptEnabled);
    }

    public static async Task<Guid> CreateRepositoryAsync(PostgresFixture fixture, Guid teamId)
    {
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var provider = new ProviderInstance
        {
            Id = Guid.NewGuid(), TeamId = teamId, Provider = ProviderKind.GitLab, DisplayName = "instance",
            BaseUrl = $"https://git-{suffix}.local", OauthClientId = "client", OauthClientSecretEnc = "enc"
        };
        var repo = new Repository
        {
            Id = Guid.NewGuid(), TeamId = teamId, ProviderInstanceId = provider.Id,
            ExternalId = $"ext-{suffix}", NamespacePath = "acme", Name = $"repo-{suffix}", FullPath = $"acme/repo-{suffix}",
            DefaultBranch = "main", Visibility = RepositoryVisibility.Private,
            WebUrl = $"https://git.local/acme/repo-{suffix}", Status = RepositoryStatus.Active
        };
        db.ProviderInstance.Add(provider);
        db.Repository.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }
}
