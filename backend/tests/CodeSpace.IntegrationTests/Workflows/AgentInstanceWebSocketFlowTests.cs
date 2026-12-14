using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Autofac;
using CodeSpace.Api.Http;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.IntegrationTests.Workflows;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AgentInstanceWebSocketFlowTests(PostgresFixture fixture) : IAsyncLifetime,
    IAgentInstanceAuthVerifier, IAgentInstancePresenceRecorder
{
    private WebApplication _app = null!;
    private DispatchFixture _seed = null!;
    private Uri _uri = null!;
    private AgentInstanceHeartbeatRecord? _heartbeat;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    public async Task InitializeAsync()
    {
        _seed = await DispatchFixture.CreateAsync(fixture);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IAgentInstanceAuthVerifier>(this);
        builder.Services.AddSingleton<IAgentInstancePresenceRecorder>(this);
        builder.Services.AddScoped(_ => _seed.Open(fixture));
        builder.Services.AddScoped(provider => provider.GetRequiredService<ILifetimeScope>().Resolve<IAgentDispatchService>());
        builder.Services.AddScoped(provider => provider.GetRequiredService<ILifetimeScope>().Resolve<CodeSpaceDbContext>());
        using var scope = fixture.BeginScope();
        builder.Services.AddSingleton(scope.Resolve<IAgentInstanceConnectionRegistry>());
        _app = builder.Build();
        _app.UseAgentInstanceWebSockets();
        await _app.StartAsync(_timeout.Token);
        _uri = new UriBuilder(_app.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _timeout.Dispose();
    }

    Task<AuthenticatedAgentInstance?> IAgentInstanceAuthVerifier.VerifyTokenAsync(string rawToken, CancellationToken cancellationToken) =>
        Task.FromResult(rawToken == "valid" ? _seed.Instance : null);

    Task IAgentInstancePresenceRecorder.RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken)
    {
        _heartbeat = record;
        return Task.CompletedTask;
    }

    private static ClientWebSocket Client(string? token = "valid")
    {
        var client = new ClientWebSocket();
        client.Options.CollectHttpResponseDetails = true;
        if (token != null) client.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        return client;
    }

    private async Task<WsEnvelope> ReceiveAsync(ClientWebSocket client)
    {
        var bytes = new byte[65536];
        var count = 0;
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await client.ReceiveAsync(bytes.AsMemory(count), _timeout.Token);
            frame.MessageType.ShouldBe(WebSocketMessageType.Text);
            count += frame.Count;
        } while (!frame.EndOfMessage);
        return JsonSerializer.Deserialize<WsEnvelope>(bytes.AsSpan(0, count), JsonSerializerOptions.Web)!;
    }

    private async Task<JsonElement> ExchangeAsync(ClientWebSocket client, string type, object payload)
    {
        var request = WsEnvelope.Create(type, Guid.NewGuid().ToString(), payload);
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, _timeout.Token);
        var result = await ReceiveAsync(client);
        result.Type.ShouldBe(type == "GrantStart" ? "StartGranted" : type + "Ack");
        result.RequestId.ShouldBe(request.RequestId);
        result.Payload.GetProperty("error").ValueKind.ShouldBe(JsonValueKind.Null);
        return result.Payload;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("revoked")]
    public async Task Rejects_unauthenticated_handshakes_before_registration(string? token)
    {
        using var client = Client(token);
        await Should.ThrowAsync<WebSocketException>(() => client.ConnectAsync(_uri, _timeout.Token));
        client.HttpStatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var registry = _app.Services.GetRequiredService<IAgentInstanceConnectionRegistry>();
        (await registry.TryPushAsync(_seed.Instance.AgentInstanceId, WsEnvelope.Create("WorkAvailable", "push", new { }), _timeout.Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Oversized_fragmented_message_closes_the_connection()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        var fragment = new byte[32768];
        await client.SendAsync(fragment, WebSocketMessageType.Text, false, _timeout.Token);
        await client.SendAsync(fragment, WebSocketMessageType.Text, false, _timeout.Token);
        var close = await client.ReceiveAsync(new ArraySegment<byte>(fragment), _timeout.Token);
        close.CloseStatus.ShouldBe(WebSocketCloseStatus.MessageTooBig);
    }

    [Fact]
    public async Task Work_available_targets_only_the_live_connection()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        await ExchangeAsync(client, "Heartbeat", new { });
        var registry = _app.Services.GetRequiredService<IAgentInstanceConnectionRegistry>();
        var frame = WsEnvelope.Create("WorkAvailable", "push", new WorkAvailableNotice(_seed.Claim.ExecutionRequestId));
        (await registry.TryPushAsync(_seed.Instance.AgentInstanceId, frame, _timeout.Token)).ShouldBeTrue();
        (await ReceiveAsync(client)).Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(_seed.Claim.ExecutionRequestId);
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);
        (await registry.TryPushAsync(_seed.Instance.AgentInstanceId, frame, _timeout.Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Heartbeat_records_presence_and_returns_server_time()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        var ack = await ExchangeAsync(client, "Heartbeat", new { });
        ack.GetProperty("serverTime").GetDateTimeOffset().ShouldBe(_heartbeat!.ReceivedAt);
        _heartbeat.AgentInstanceId.ShouldBe(_seed.Instance.AgentInstanceId);
    }

    [Fact]
    public async Task Socket_drives_claim_grant_start_progress_and_completion()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        var claim = await ExchangeAsync(client, "Claim", _seed.Claim);
        var lease = claim.GetProperty("lease");
        lease.GetProperty("leaseGeneration").GetString().ShouldBe("1");
        await ExchangeAsync(client, "GrantStart", lease);
        var current = lease.Deserialize<DispatchLease>(JsonSerializerOptions.Web)!;
        await ExchangeAsync(client, "RunStarted", new RunStartedNotice(current.AgentRunId, current.LeaseId, 1, "session"));
        var renewed = await ExchangeAsync(client, "Heartbeat", lease);
        renewed.GetProperty("leaseExpiresAt").GetDateTimeOffset().ShouldBeGreaterThan(current.LeaseExpiresAt);
        var progress = await ExchangeAsync(client, "RunProgress", new RunProgressNotice(current.AgentRunId, current.LeaseId, 1, Guid.NewGuid(), "working"));
        progress.GetProperty("eventSeq").GetString().ShouldBe("4");
        await ExchangeAsync(client, "RunCompleted", DispatchFixture.Completion(current));
    }

    [Fact]
    public async Task Cancel_pushes_live_and_replays_on_replacement_connection()
    {
        using var scope = _seed.Open(fixture);
        var service = scope.Resolve<IAgentDispatchService>();
        var lease = await _seed.StartAsync(service);
        using var first = Client();
        await first.ConnectAsync(_uri, _timeout.Token);
        await ExchangeAsync(first, "Heartbeat", new { });
        await service.RequestCancelAsync(_seed.Instance.TeamId, lease.AgentRunId);
        (await ReceiveAsync(first)).Type.ShouldBe("CancelRequested");
        using var replacement = Client();
        await replacement.ConnectAsync(_uri, _timeout.Token);
        var push = await ReceiveAsync(replacement);
        push.Type.ShouldBe("CancelRequested");
        push.Payload.GetProperty("agentRunId").GetGuid().ShouldBe(lease.AgentRunId);
        var ack = await ExchangeAsync(replacement, "Reconcile", new ReconcileRequest(lease.AgentRunId, "session"));
        ack.GetProperty("lease").GetProperty("leaseGeneration").GetString().ShouldBe("2");
    }
}
