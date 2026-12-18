using Autofac;
using CodeSpace.Core;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Core.Services.Agents.Instances;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Shouldly;

namespace CodeSpace.UnitTests.Agents;

public sealed class AgentDispatchPortRegistrationTests
{
    private static IContainer Build(HostPorts? ports = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["CodeSpaceStore:ConnectionString"] = "Host=unused;Database=unused"
        }).Build();
        var builder = new ContainerBuilder();
        if (ports != null) builder.RegisterInstance(ports).AsImplementedInterfaces();
        builder.RegisterInstance(NullLoggerFactory.Instance).As<ILoggerFactory>();
        builder.RegisterGeneric(typeof(Logger<>)).As(typeof(ILogger<>));
        builder.RegisterModule(new CodeSpaceModule(Log.Logger, configuration));
        return builder.Build();
    }

    [Theory]
    [InlineData(typeof(IAgentInstanceAuthVerifier))]
    [InlineData(typeof(IAgentInstanceEligibilityReader))]
    [InlineData(typeof(IAgentInstancePresenceRecorder))]
    [InlineData(typeof(IBoardExecutionEventSink))]
    public void Module_preserves_existing_instance_ports_and_board_sink(Type service)
    {
        var ports = new HostPorts();
        using var container = Build(ports);
        using var scope = container.BeginLifetimeScope();
        scope.Resolve(service).ShouldBeSameAs(ports);
    }

    [Fact]
    public void Production_ports_are_shared_only_within_their_scope()
    {
        using var container = Build();
        using var first = container.BeginLifetimeScope();
        using var second = container.BeginLifetimeScope();
        var ports = first.Resolve<IAgentInstanceAuthVerifier>();
        ports.ShouldBeOfType<AgentInstancePorts>();
        first.Resolve<IAgentInstancePresenceRecorder>().ShouldBeSameAs(ports);
        second.Resolve<IAgentInstanceAuthVerifier>().ShouldNotBeSameAs(ports);
        var sink = first.Resolve<IBoardExecutionEventSink>();
        first.Resolve<IBoardExecutionEventSink>().ShouldBeSameAs(sink);
        second.Resolve<IBoardExecutionEventSink>().ShouldNotBeSameAs(sink);
    }

    [Fact]
    public async Task Default_eligibility_is_scoped_and_denies_claims_without_an_assignment_source()
    {
        using var container = Build();
        using var first = container.BeginLifetimeScope();
        using var second = container.BeginLifetimeScope();
        var reader = first.Resolve<IAgentInstanceEligibilityReader>();
        first.Resolve<IAgentInstanceEligibilityReader>().ShouldBeSameAs(reader);
        second.Resolve<IAgentInstanceEligibilityReader>().ShouldNotBeSameAs(reader);

        var instance = new AuthenticatedAgentInstance(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "client", "codex-cli", "codex", "linux", null, "Active", true);
        var result = await reader.CheckAsync(new(instance, Guid.NewGuid(), "Manual"), CancellationToken.None);
        result.Assignment.ShouldBeNull();
        result.Error.ShouldBe("Ineligible");
    }

    private sealed class HostPorts : IAgentInstanceAuthVerifier, IAgentInstanceEligibilityReader,
        IAgentInstancePresenceRecorder, IBoardExecutionEventSink
    {
        public Task<AuthenticatedAgentInstance?> VerifyTokenAsync(string rawToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AgentInstanceEligibilityResult> CheckAsync(AgentInstanceEligibilityQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<BoardEventDeliveryResult> DeliverAsync(BoardExecutionEventEnvelope envelope, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
