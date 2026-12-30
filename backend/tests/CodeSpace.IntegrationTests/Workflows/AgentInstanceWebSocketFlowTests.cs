using System.Net.WebSockets;
using System.Text.Json;
using Autofac;
using CodeSpace.Api.Http;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.IntegrationTests.Infrastructure;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Commands.Agents;
using CodeSpace.Messages.Queries.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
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
    private volatile string _lifecycle = "Active";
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
        builder.Services.AddScoped(provider => provider.GetRequiredService<ILifetimeScope>().Resolve<AgentInstanceTrialStore>());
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
        Task.FromResult(rawToken == "valid" ? _seed.Instance with { LifecycleStatus = _lifecycle } : null);

    Task IAgentInstancePresenceRecorder.RecordHeartbeatAsync(AgentInstanceHeartbeatRecord record, CancellationToken cancellationToken)
    {
        _heartbeat = record;
        return Task.CompletedTask;
    }

    private static ClientWebSocket Client() => new();

    private async Task AuthenticateAsync(ClientWebSocket client, Uri uri, string? token = "valid")
    {
        await client.ConnectAsync(uri, _timeout.Token);
        await ExchangeAsync(client, "Authenticate", new { token });
    }

    private async Task ExpectRejectionAsync(ClientWebSocket client, Uri uri, string? token)
    {
        await client.ConnectAsync(uri, _timeout.Token);
        var frame = token == null ? WsEnvelope.Create("Heartbeat", "early", new { })
            : WsEnvelope.Create("Authenticate", "auth", new { token });
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions),
            WebSocketMessageType.Text, true, _timeout.Token);
        var response = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), _timeout.Token);
        response.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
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

    private async Task<JsonElement> ExchangeAsync(ClientWebSocket client, string type, object payload, string? expectedError = null)
    {
        var request = WsEnvelope.Create(type, Guid.NewGuid().ToString(), payload);
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, _timeout.Token);
        var result = await ReceiveAsync(client);
        result.Type.ShouldBe(type == "GrantStart" ? "StartGranted" : type + "Ack");
        result.RequestId.ShouldBe(request.RequestId);
        result.Payload.GetProperty("error").GetString().ShouldBe(expectedError);
        return result.Payload;
    }

    private async Task<WebApplication> StartBindingHostAsync(ILifetimeScope root, bool enableBoardDispatchScan = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (enableBoardDispatchScan)
            builder.Configuration["AgentInstances:BoardTaskHeartbeatScanSeconds"] = "0";
        builder.Services.AddSingleton(root.Resolve<IAgentInstanceConnectionRegistry>());
        builder.Services.AddScoped(_ => fixture.BeginScope());
        builder.Services.AddScoped(p => p.GetRequiredService<ILifetimeScope>().Resolve<IAgentInstanceAuthVerifier>());
        builder.Services.AddScoped(p => p.GetRequiredService<ILifetimeScope>().Resolve<IAgentInstancePresenceRecorder>());
        builder.Services.AddScoped(p => p.GetRequiredService<ILifetimeScope>().Resolve<IAgentDispatchService>());
        builder.Services.AddScoped(p => p.GetRequiredService<ILifetimeScope>().Resolve<CodeSpaceDbContext>());
        builder.Services.AddScoped(provider => provider.GetRequiredService<ILifetimeScope>().Resolve<AgentInstanceTrialStore>());
        if (enableBoardDispatchScan)
            builder.Services.AddScoped(provider => provider.GetRequiredService<ILifetimeScope>().Resolve<BoardDispatchLifecycleService>());
        var host = builder.Build();
        host.UseAgentInstanceWebSockets();
        await host.StartAsync(_timeout.Token);
        return host;
    }

    [Fact]
    public async Task Trial_reconnect_protects_replayed_work_from_late_failure_on_old_socket()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;
        using var client = Client();
        var requestId = Guid.NewGuid();
        using var old = root.Resolve<IAgentInstanceConnectionRegistry>().Register(binding.InstanceId, async (_, _) =>
        {
            await AuthenticateAsync(client, uri, binding.RawToken);
            var notice = await ReceiveAsync(client);
            notice.Type.ShouldBe("WorkAvailable");
            notice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(requestId);
            throw new WebSocketException();
        }, () => { });
        await Should.ThrowAsync<AgentInstanceException>(() => team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "retry", requestId)));
        await ExchangeAsync(client, "Claim", new ClaimRequest(requestId, Guid.NewGuid(), "Auto"));
    }

    [Fact]
    public async Task Trial_reconnect_finishes_ordered_replay_before_live_work()
    {
        var registry = new CapturingRegistry();
        var socket = new BlockingSocket(WebSocketCloseStatus.NormalClosure);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        using var scope = fixture.BeginScope();
        var db = scope.Resolve<CodeSpaceDbContext>();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 2; index++)
            db.AgentInstanceTrial.Add(new()
            {
                TeamId = _seed.Instance.TeamId, AgentInstanceId = _seed.Instance.AgentInstanceId,
                ExecutionRequestId = ids[index], Prompt = "trial", CreatedAt = now.AddSeconds(index - 2), ExpiresAt = now.AddMinutes(4)
            });
        await db.SaveChangesAsync();
        var connection = ConnectAsync(socket, registry);
        await socket.Sending.Task.WaitAsync(_timeout.Token);
        var live = registry.Send(WsEnvelope.Create("WorkAvailable", "live", new WorkAvailableNotice(ids[2])), _timeout.Token);
        socket.FinishSend.SetResult();
        await live.WaitAsync(_timeout.Token);
        await socket.Receiving.Task.WaitAsync(_timeout.Token);
        socket.ReceiveFrame.SetResult();
        await connection.WaitAsync(_timeout.Token);
        socket.Notices.ShouldBe(ids);
    }

    [Fact]
    public async Task Trial_retry_resends_pending_work_on_the_same_socket()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;
        using var client = Client();
        await AuthenticateAsync(client, uri, binding.RawToken);
        await ExchangeAsync(client, "Heartbeat", new { });
        var requestId = Guid.NewGuid();
        var command = new SubmitAgentInstanceTrialCommand(binding.InstanceId, "retry", requestId);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await team.Send(command)).Dispatched.ShouldBeTrue();
            var heartbeat = WsEnvelope.Create("Heartbeat", "barrier", new { });
            await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(heartbeat, WsEnvelope.JsonOptions),
                WebSocketMessageType.Text, true, _timeout.Token);
            var notice = await ReceiveAsync(client);
            notice.Type.ShouldBe("WorkAvailable");
            notice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(requestId);
            (await ReceiveAsync(client)).Type.ShouldBe("HeartbeatAck");
        }
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);
    }

    [Fact]
    public async Task Trial_reconnect_resends_only_unexpired_pending_requests()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding() with { AutoAcceptEnabled = true });
        var other = await team.Send(team.Binding("other") with { AutoAcceptEnabled = true });
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;
        using var initial = Client();
        await AuthenticateAsync(initial, uri, binding.RawToken);
        await ExchangeAsync(initial, "Heartbeat", new { });
        var first = await team.Send(new SubmitAgentInstanceTrialCommand(binding.InstanceId, "first"));
        (await ReceiveAsync(initial)).Type.ShouldBe("WorkAvailable");
        await initial.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);

        var secondId = Guid.NewGuid();
        var db = root.Resolve<CodeSpaceDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_instance_trial (execution_request_id,team_id,agent_instance_id,prompt,created_at,expires_at) VALUES
            (gen_random_uuid(),{team.Id},{other.InstanceId},'other',now(),now()+interval '5 minutes'),
            (gen_random_uuid(),{team.Id},{binding.InstanceId},'expired',now()-interval '6 minutes',now()-interval '1 minute'),
            ({secondId},{team.Id},{binding.InstanceId},'second',now(),now()+interval '5 minutes')
            """, _timeout.Token);
        await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "pause"));
        using var paused = Client();
        await AuthenticateAsync(paused, uri, binding.RawToken);
        await ExchangeAsync(paused, "Heartbeat", new { });
        await paused.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);
        await team.Send(new ChangeAgentInstanceStateCommand(binding.InstanceId, 2, "resume"));

        using var replacement = Client();
        await AuthenticateAsync(replacement, uri, binding.RawToken);
        var heartbeat = WsEnvelope.Create("Heartbeat", "barrier", new { });
        await replacement.SendAsync(JsonSerializer.SerializeToUtf8Bytes(heartbeat, WsEnvelope.JsonOptions), WebSocketMessageType.Text, true, _timeout.Token);
        foreach (var expected in new[] { first.ExecutionRequestId, secondId })
        {
            var frame = await ReceiveAsync(replacement);
            frame.Type.ShouldBe("WorkAvailable");
            frame.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(expected);
        }
        (await ReceiveAsync(replacement)).Type.ShouldBe("HeartbeatAck");
        var claim = new ClaimRequest(first.ExecutionRequestId, Guid.NewGuid(), "Auto");
        var accepted = await ExchangeAsync(replacement, "Claim", claim);
        var replay = await ExchangeAsync(replacement, "Claim", claim);
        replay.GetProperty("lease").GetRawText().ShouldBe(accepted.GetProperty("lease").GetRawText());
    }

    [Fact]
    public async Task Real_binding_rechecks_paused_and_revoked_credentials_on_existing_socket()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding());
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;
        using var client = Client();
        await AuthenticateAsync(client, uri, binding.RawToken);
        await ExchangeAsync(client, "Heartbeat", new { });
        await t.Send(new CodeSpace.Messages.Commands.Agents.ChangeAgentInstanceStateCommand(binding.InstanceId, 1, "pause"));
        await ExchangeAsync(client, "Heartbeat", new { });
        await t.Send(new CodeSpace.Messages.Commands.Agents.ChangeAgentInstanceStateCommand(binding.InstanceId, 2, "revoke"));
        var frame = WsEnvelope.Create("Heartbeat", "after-revoke", new { });
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame, JsonSerializerOptions.Web), WebSocketMessageType.Text, true, _timeout.Token);
        var closed = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), _timeout.Token);
        closed.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
        using var replacement = Client();
        await ExpectRejectionAsync(replacement, uri, binding.RawToken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("revoked")]
    public async Task Rejects_invalid_first_message_before_registration(string? token)
    {
        using var client = Client();
        if (token == null) client.Options.SetRequestHeader("Authorization", "Bearer valid");
        await ExpectRejectionAsync(client, _uri, token);
        var registry = _app.Services.GetRequiredService<IAgentInstanceConnectionRegistry>();
        (await registry.TryPushAsync(_seed.Instance.AgentInstanceId, WsEnvelope.Create("WorkAvailable", "push", new { }), _timeout.Token)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("{", WebSocketMessageType.Text)]
    [InlineData("{}", WebSocketMessageType.Binary)]
    [InlineData("oversized", WebSocketMessageType.Text)]
    public async Task Rejects_malformed_authentication(string content, WebSocketMessageType type)
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        var data = content == "oversized" ? new byte[4097] : System.Text.Encoding.UTF8.GetBytes(content);
        await client.SendAsync(data, type, true, _timeout.Token);
        var close = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), _timeout.Token);
        close.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
    }

    [Fact]
    public async Task Idle_client_times_out_without_registering()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var result = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), deadline.Token);
            result.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            // 取消正在等待的 ReceiveAsync 时，底层连接可能直接断开。
        }
        var registry = _app.Services.GetRequiredService<IAgentInstanceConnectionRegistry>();
        (await registry.TryPushAsync(_seed.Instance.AgentInstanceId, WsEnvelope.Create("WorkAvailable", "push", new { }), _timeout.Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Accepts_fragmented_authentication_before_first_heartbeat()
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        var frame = WsEnvelope.Create("Authenticate", "fragmented", new { token = "valid" });
        var data = JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions);
        await client.SendAsync(data.AsMemory(0, 8), WebSocketMessageType.Text, false, _timeout.Token);
        await client.SendAsync(data.AsMemory(8), WebSocketMessageType.Text, true, _timeout.Token);
        var response = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), _timeout.Token);
        response.MessageType.ShouldBe(WebSocketMessageType.Text);
        await ExchangeAsync(client, "Heartbeat", new { });
    }

    [Fact]
    public async Task Paused_instance_can_finish_existing_work_across_reconnect_but_cannot_claim()
    {
        using var scope = _seed.Open(fixture);
        var lease = await _seed.StartAsync(scope.Resolve<IAgentDispatchService>());
        using var client = Client();
        await AuthenticateAsync(client, _uri);
        _lifecycle = "Paused";
        await ExchangeAsync(client, "Heartbeat", lease);
        await ExchangeAsync(client, "RunProgress", new RunProgressNotice(lease.AgentRunId, lease.LeaseId, 1, Guid.NewGuid(), "working"));
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, _timeout.Token);

        using var replacement = Client();
        await AuthenticateAsync(replacement, _uri);
        var ack = await ExchangeAsync(replacement, "Reconcile", new ReconcileRequest(lease.AgentRunId, "session"));
        var renewed = ack.GetProperty("lease").Deserialize<DispatchLease>(WsEnvelope.JsonOptions)!;
        renewed.LeaseGeneration.ShouldBe(2);
        await ExchangeAsync(replacement, "RunCompleted", DispatchFixture.Completion(renewed));
        await ExchangeAsync(replacement, "Claim", new ClaimRequest(Guid.NewGuid(), Guid.NewGuid(), "Manual"), "Ineligible");
    }

    [Theory]
    [InlineData("Revoked")]
    [InlineData("Unknown")]
    public async Task Rejects_disallowed_instance_status_even_with_a_recognized_token(string lifecycle)
    {
        _lifecycle = lifecycle;
        using var client = Client();
        await ExpectRejectionAsync(client, _uri, "valid");
    }

    [Fact]
    public async Task Oversized_fragmented_message_closes_the_connection()
    {
        using var client = Client();
        await AuthenticateAsync(client, _uri);
        var fragment = new byte[32768];
        await client.SendAsync(fragment, WebSocketMessageType.Text, false, _timeout.Token);
        await client.SendAsync(fragment, WebSocketMessageType.Text, false, _timeout.Token);
        var close = await client.ReceiveAsync(new ArraySegment<byte>(fragment), _timeout.Token);
        close.CloseStatus.ShouldBe(WebSocketCloseStatus.MessageTooBig);
    }

    private Task ConnectAsync(BlockingSocket socket, CapturingRegistry registry)
    {
        var middleware = new AgentInstanceWsMiddleware(_ => Task.CompletedTask,
            _app.Services.GetRequiredService<IServiceScopeFactory>(), registry);
        var context = new DefaultHttpContext { RequestAborted = _timeout.Token };
        context.Features.Set<IHttpWebSocketFeature>(socket);
        return middleware.InvokeAsync(context);
    }

    [Fact]
    public async Task Malformed_frame_after_disconnect_unregisters_without_sending_close()
    {
        var registry = new CapturingRegistry();
        var socket = new BlockingSocket(WebSocketCloseStatus.InvalidPayloadData);
        var connection = ConnectAsync(socket, registry);
        await socket.Receiving.Task.WaitAsync(_timeout.Token);
        socket.Abort();
        socket.ReceiveFrame.SetResult();
        await connection.WaitAsync(_timeout.Token);
        registry.Unregistered.Task.IsCompletedSuccessfully.ShouldBeTrue();
        socket.CloseStatus.ShouldBeNull();
        socket.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Shutdown_aborts_when_the_close_frame_cannot_be_written()
    {
        var registry = new CapturingRegistry();
        var socket = new BlockingSocket(WebSocketCloseStatus.NormalClosure, stallClose: true);
        var connection = ConnectAsync(socket, registry);
        await socket.Receiving.Task.WaitAsync(_timeout.Token);
        socket.ReceiveFrame.SetResult();
        await connection.WaitAsync(TimeSpan.FromSeconds(8), _timeout.Token);
        socket.CloseStatus.ShouldBe(WebSocketCloseStatus.NormalClosure);
        socket.State.ShouldBe(WebSocketState.Aborted);
        socket.Disposed.ShouldBeTrue();
        registry.Unregistered.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Shutdown_aborts_a_stalled_push_when_draining_times_out()
    {
        var registry = new CapturingRegistry();
        var socket = new BlockingSocket(WebSocketCloseStatus.MessageTooBig);
        var connection = ConnectAsync(socket, registry);
        await socket.Receiving.Task.WaitAsync(_timeout.Token);
        var push = registry.Send(WsEnvelope.Create("WorkAvailable", "push", new { }), _timeout.Token);
        await socket.Sending.Task.WaitAsync(_timeout.Token);
        socket.ReceiveFrame.SetResult();
        try
        {
            await connection.WaitAsync(TimeSpan.FromSeconds(8), _timeout.Token);
            socket.State.ShouldBe(WebSocketState.Aborted);
            socket.SendToken.IsCancellationRequested.ShouldBeTrue();
            socket.CloseStatus.ShouldBeNull();
            socket.Disposed.ShouldBeTrue();
        }
        finally
        {
            socket.FinishSend.SetResult();
            await push.WaitAsync(_timeout.Token);
        }
    }

    [Theory]
    [InlineData(WebSocketCloseStatus.NormalClosure)]
    [InlineData(WebSocketCloseStatus.InvalidMessageType)]
    [InlineData(WebSocketCloseStatus.MessageTooBig)]
    [InlineData(WebSocketCloseStatus.InvalidPayloadData)]
    [InlineData(WebSocketCloseStatus.PolicyViolation)]
    [InlineData(null)]
    public async Task Shutdown_unregisters_and_drains_a_push_before_close_or_dispose(WebSocketCloseStatus? expected)
    {
        var registry = new CapturingRegistry();
        var socket = new BlockingSocket(expected);
        var connection = ConnectAsync(socket, registry);
        await socket.Receiving.Task.WaitAsync(_timeout.Token);
        var frame = WsEnvelope.Create("WorkAvailable", "push", new { });
        var push = registry.Send(frame, _timeout.Token);
        await socket.Sending.Task.WaitAsync(_timeout.Token);
        var queuedPush = registry.Send(frame, _timeout.Token);
        if (expected == WebSocketCloseStatus.PolicyViolation) _lifecycle = "Revoked";
        socket.ReceiveFrame.SetResult();
        await registry.Unregistered.Task.WaitAsync(_timeout.Token);
        var closedEarly = socket.CloseStatus != null || socket.Disposed;
        var latePush = registry.Send(frame, _timeout.Token);
        socket.FinishSend.SetResult();
        await connection.WaitAsync(_timeout.Token);
        await push.WaitAsync(_timeout.Token);
        closedEarly.ShouldBeFalse();
        socket.CloseStatus.ShouldBe(expected);
        socket.Disposed.ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => queuedPush.WaitAsync(_timeout.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => latePush.WaitAsync(_timeout.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => registry.Send(frame, _timeout.Token));
        socket.SendCount.ShouldBe(1);
    }

    private sealed class CapturingRegistry : IAgentInstanceConnectionRegistry, IDisposable
    {
        public TaskCompletionSource Unregistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<WsEnvelope, CancellationToken, Task> Send { get; private set; } = null!;

        public IDisposable Register(Guid agentInstanceId, Func<WsEnvelope, CancellationToken, Task> send, Action disconnect)
        {
            Send = send;
            return this;
        }

        public void Dispose() => Unregistered.SetResult();
        public Task<bool> TryPushAsync(Guid agentInstanceId, WsEnvelope envelope, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class BlockingSocket(WebSocketCloseStatus? expected, bool stallClose = false) : WebSocket, IHttpWebSocketFeature
    {
        public TaskCompletionSource Receiving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReceiveFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendCount { get; private set; }
        public List<Guid> Notices { get; } = [];
        public bool Disposed { get; private set; }
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => Task.FromResult<WebSocket>(this);
        public CancellationToken SendToken { get; private set; }
        private bool _sentAuthentication;
        private bool _receivedAck;
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        private WebSocketCloseStatus? _status;
        public override WebSocketCloseStatus? CloseStatus => _status;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => Disposed = true;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            throw new NotSupportedException();

        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
        {
            _status = status;
            return stallClose ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            if (!_receivedAck)
            {
                _receivedAck = true;
                JsonSerializer.Deserialize<WsEnvelope>(buffer.AsSpan(), WsEnvelope.JsonOptions)!.Type.ShouldBe("AuthenticateAck");
                return Task.CompletedTask;
            }
            SendCount++;
            var frame = JsonSerializer.Deserialize<WsEnvelope>(buffer.AsSpan(), WsEnvelope.JsonOptions)!;
            if (frame.Payload.TryGetProperty("executionRequestId", out var requestId)) Notices.Add(requestId.GetGuid());
            SendToken = token;
            Sending.TrySetResult();
            return FinishSend.Task;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            if (!_sentAuthentication)
            {
                _sentAuthentication = true;
                var auth = WsEnvelope.Create("Authenticate", "test", new { token = "valid" });
                var data = JsonSerializer.SerializeToUtf8Bytes(auth, WsEnvelope.JsonOptions);
                data.CopyTo(buffer.AsSpan());
                return new(data.Length, WebSocketMessageType.Text, true);
            }
            Receiving.SetResult();
            await ReceiveFrame.Task.WaitAsync(token);
            switch (expected)
            {
                case WebSocketCloseStatus.NormalClosure: return new(0, WebSocketMessageType.Close, true);
                case WebSocketCloseStatus.InvalidMessageType: return new(0, WebSocketMessageType.Binary, true);
                case WebSocketCloseStatus.MessageTooBig: return new(buffer.Count, WebSocketMessageType.Text, false);
                case WebSocketCloseStatus.InvalidPayloadData: return new(0, WebSocketMessageType.Text, true);
                case WebSocketCloseStatus.PolicyViolation:
                    var heartbeat = WsEnvelope.Create("Heartbeat", "heartbeat", new { });
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(heartbeat, JsonSerializerOptions.Web);
                    bytes.CopyTo(buffer.AsSpan());
                    return new(bytes.Length, WebSocketMessageType.Text, true);
                default: throw new WebSocketException();
            }
        }
    }

    [Fact]
    public async Task Work_available_targets_only_the_live_connection()
    {
        using var client = Client();
        await AuthenticateAsync(client, _uri);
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
        await AuthenticateAsync(client, _uri);
        var ack = await ExchangeAsync(client, "Heartbeat", new { });
        ack.GetProperty("serverTime").GetDateTimeOffset().ShouldBe(_heartbeat!.ReceivedAt);
        _heartbeat.AgentInstanceId.ShouldBe(_seed.Instance.AgentInstanceId);
    }

    [Theory]
    [InlineData("not-a-string")]
    [InlineData("too-long")]
    [InlineData("has-nul")]
    public async Task Rejects_invalid_device_label_during_authentication(string kind)
    {
        using var client = Client();
        await client.ConnectAsync(_uri, _timeout.Token);
        object payload = kind switch
        {
            "not-a-string" => new { token = "valid", deviceLabel = 123 },
            "too-long" => new { token = "valid", deviceLabel = new string('x', AgentInstanceProfileMetadata.MaxDeviceLabelLength + 1) },
            _ => new { token = "valid", deviceLabel = "bad\0label" }
        };
        var frame = WsEnvelope.Create("Authenticate", "auth-bad-label", payload);
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame, WsEnvelope.JsonOptions),
            WebSocketMessageType.Text, true, _timeout.Token);
        var response = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), _timeout.Token);
        response.CloseStatus.ShouldBe(WebSocketCloseStatus.PolicyViolation);
    }

    [Fact]
    public async Task Authenticate_and_heartbeat_persist_device_label_and_preserve_on_omission()
    {
        var t = await DeviceTeam.Create(fixture);
        var hostDeviceKey = "device-" + Guid.NewGuid().ToString("N");
        var first = await t.Send(t.Binding("profile-a") with { HostDeviceKey = hostDeviceKey });
        var second = await t.Send(t.Binding("profile-b") with { HostDeviceKey = hostDeviceKey });
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;

        using var client = Client();
        await client.ConnectAsync(uri, _timeout.Token);
        await ExchangeAsync(client, "Authenticate", new { token = first.RawToken, deviceLabel = "  MacBook-Pro (a1b2c3d4)  " });

        (await t.Send(new GetAgentInstanceQuery(first.InstanceId))).DeviceLabel.ShouldBe("MacBook-Pro (a1b2c3d4)");
        (await t.Send(new ListAgentInstancesQuery())).Items.Single(x => x.Id == first.InstanceId).DeviceLabel
            .ShouldBe("MacBook-Pro (a1b2c3d4)");
        (await t.Send(new ListAgentInstancesQuery())).Items.Single(x => x.Id == second.InstanceId).DeviceLabel
            .ShouldBe(second.InstanceId.ToString("N")[^6..]);

        await ExchangeAsync(client, "Heartbeat", new { });
        (await t.Send(new GetAgentInstanceQuery(first.InstanceId))).DeviceLabel.ShouldBe("MacBook-Pro (a1b2c3d4)");

        await ExchangeAsync(client, "Heartbeat", new { deviceLabel = "MacBook-Studio (a1b2c3d4)" });
        (await t.Send(new GetAgentInstanceQuery(first.InstanceId))).DeviceLabel.ShouldBe("MacBook-Studio (a1b2c3d4)");

        await ExchangeAsync(client, "Heartbeat",
            new { deviceLabel = new string('z', AgentInstanceProfileMetadata.MaxDeviceLabelLength + 1) },
            expectedError: "Invalid");
        (await t.Send(new GetAgentInstanceQuery(first.InstanceId))).DeviceLabel.ShouldBe("MacBook-Studio (a1b2c3d4)");

        await ExchangeAsync(client, "Heartbeat", new { deviceLabel = "bad\0label" }, expectedError: "Invalid");
        (await t.Send(new GetAgentInstanceQuery(first.InstanceId))).DeviceLabel.ShouldBe("MacBook-Studio (a1b2c3d4)");
    }

    [Fact]
    public async Task Heartbeat_persists_three_state_mapped_repository_ids_and_rejects_invalid_payloads()
    {
        var t = await DeviceTeam.Create(fixture);
        var binding = await t.Send(t.Binding("mapped-repos"));
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;

        var repoA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var repoB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var repoC = Guid.Parse("00000000-0000-0000-0000-00000000000c");

        async Task<string> ReadCapabilitiesJsonAsync()
        {
            using var scope = fixture.BeginScope();
            var db = scope.Resolve<CodeSpaceDbContext>();
            return await db.AgentInstancePresence.AsNoTracking()
                .Where(row => row.TeamId == t.Id && row.AgentInstanceId == binding.InstanceId)
                .Select(row => row.ReportedCapabilitiesJson)
                .SingleAsync(_timeout.Token);
        }

        using var client = Client();
        await AuthenticateAsync(client, uri, binding.RawToken);
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBeNull();

        await ExchangeAsync(client, "Heartbeat", new { });
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBeNull();
        (await ReadCapabilitiesJsonAsync()).ShouldBe("{}");

        await ExchangeAsync(client, "Heartbeat", new { mappedRepositoryIds = new[] { repoB, repoA, repoA } });
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoA, repoB]);

        await ExchangeAsync(client, "Heartbeat", new { });
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoA, repoB]);

        var overLimit = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToArray();
        await ExchangeAsync(client, "Heartbeat", new { mappedRepositoryIds = overLimit }, expectedError: "Invalid");
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoA, repoB]);

        await ExchangeAsync(client, "Heartbeat", new { mappedRepositoryIds = new[] { Guid.Empty } }, expectedError: "Invalid");
        (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoA, repoB]);

        await ExchangeAsync(client, "Heartbeat", new { mappedRepositoryIds = Array.Empty<Guid>() });
        var cleared = (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds;
        cleared.ShouldNotBeNull();
        cleared.ShouldBeEmpty();
        using (var doc = JsonDocument.Parse(await ReadCapabilitiesJsonAsync()))
        {
            doc.RootElement.GetProperty("mappedRepositoryIds").GetArrayLength().ShouldBe(0);
            doc.RootElement.TryGetProperty("reportedAt", out _).ShouldBeTrue();
        }

        await ExchangeAsync(client, "Heartbeat", new { });
        var preservedEmpty = (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds;
        preservedEmpty.ShouldNotBeNull();
        preservedEmpty.ShouldBeEmpty();

        var tiedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        using (var scope = fixture.BeginScope())
        {
            var recorder = scope.Resolve<IAgentInstancePresenceRecorder>();
            await recorder.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, tiedAt, null, [repoA]), _timeout.Token);
            (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoA]);

            await recorder.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, tiedAt, null, [repoC]), _timeout.Token);
            (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoC]);

            await recorder.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, tiedAt, null, null), _timeout.Token);
            (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldBe([repoC]);

            await recorder.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, tiedAt, null, []), _timeout.Token);
            (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldNotBeNull().ShouldBeEmpty();

            await recorder.RecordHeartbeatAsync(new(t.Id, binding.InstanceId, tiedAt.AddSeconds(-1), null, [repoA]), _timeout.Token);
            (await t.Send(new GetAgentInstanceQuery(binding.InstanceId))).MappedRepositoryIds.ShouldNotBeNull().ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Leased_heartbeat_pushes_second_board_card_when_max_concurrent_runs_allows_without_resetting_window()
    {
        var team = await DeviceTeam.Create(fixture);
        var binding = await team.Send(team.Binding("conc-ws") with
        {
            AutoAcceptEnabled = true,
            MaxConcurrentRuns = 2
        });

        var groupId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var slug = $"ws-conc-{boardId:N}";
        using (var seedScope = fixture.BeginScope())
        {
            var db = seedScope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO board_group (id, team_id, slug, name, created_by, last_modified_by)
                VALUES ({groupId}, {team.Id}, {slug}, 'WS concurrency group', {team.Member}, {team.Member});
                INSERT INTO board (id, team_id, group_id, slug, name, created_by, last_modified_by)
                VALUES ({boardId}, {team.Id}, {groupId}, {slug}, 'WS concurrency board', {team.Member}, {team.Member});
                """, _timeout.Token);
        }

        async Task<Guid> SeedBoardCardAsync(int cardNumber)
        {
            var cardId = Guid.NewGuid();
            var requestId = Guid.NewGuid();
            var deadline = DateTimeOffset.UtcNow.AddHours(1);
            using var seedScope = fixture.BeginScope();
            var db = seedScope.Resolve<CodeSpaceDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO board_card (
                    id, team_id, board_id, card_number, title, description_md, status, completion_policy,
                    labels_jsonb, repository_id, active_lease_id, current_execution_request_id,
                    assignment_revision, dispatch_mode, target_assignee_user_id, target_agent_instance_id,
                    dispatch_deadline_at, current_agent_run_id, dispatch_managed, created_by, last_modified_by)
                VALUES (
                    {cardId}, {team.Id}, {boardId}, {cardNumber}, {$"ws-card-{cardNumber}"}, 'ws concurrency test',
                    'PendingDispatch', 'ExternalConfirm', '[]'::jsonb, NULL, NULL, {requestId},
                    1, 'Instance', {team.Member}, {binding.InstanceId},
                    {deadline}, NULL, TRUE, {team.Member}, {team.Member})
                """, _timeout.Token);
            return requestId;
        }

        var req1 = await SeedBoardCardAsync(1);
        using var root = fixture.BeginScope();
        await using var host = await StartBindingHostAsync(root, enableBoardDispatchScan: true);
        var uri = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws/agent-instances" }.Uri;

        using var client = Client();
        await AuthenticateAsync(client, uri, binding.RawToken);
        var firstNotice = await ReceiveAsync(client);
        firstNotice.Type.ShouldBe("WorkAvailable");
        firstNotice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(req1);

        var claim1 = await ExchangeAsync(client, "Claim", new ClaimRequest(req1, Guid.NewGuid(), "Auto"));
        var lease1 = claim1.GetProperty("lease").Deserialize<DispatchLease>(WsEnvelope.JsonOptions)!;
        await ExchangeAsync(client, "GrantStart", lease1);
        await ExchangeAsync(client, "RunStarted", new RunStartedNotice(lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration, "s1"));

        var req2 = await SeedBoardCardAsync(2);
        var hb1 = WsEnvelope.Create("Heartbeat", "hb-1", new HeartbeatNotice(lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration));
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(hb1, WsEnvelope.JsonOptions),
            WebSocketMessageType.Text, true, _timeout.Token);
        var secondNotice = await ReceiveAsync(client);
        secondNotice.Type.ShouldBe("WorkAvailable");
        secondNotice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(req2);
        var hb1Ack = await ReceiveAsync(client);
        hb1Ack.Type.ShouldBe("HeartbeatAck");
        hb1Ack.RequestId.ShouldBe("hb-1");
        hb1Ack.Payload.GetProperty("error").GetString().ShouldBeNull();

        await ExchangeAsync(client, "Heartbeat", new HeartbeatNotice(lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration));

        var claim2 = await ExchangeAsync(client, "Claim", new ClaimRequest(req2, Guid.NewGuid(), "Auto"));
        var lease2 = claim2.GetProperty("lease").Deserialize<DispatchLease>(WsEnvelope.JsonOptions)!;
        var req3 = await SeedBoardCardAsync(3);
        await ExchangeAsync(client, "Heartbeat", new HeartbeatNotice(lease1.AgentRunId, lease1.LeaseId, lease1.LeaseGeneration));

        await ExchangeAsync(client, "RunCompleted", DispatchFixture.Completion(lease1));
        var hb4 = WsEnvelope.Create("Heartbeat", "hb-4", new HeartbeatNotice(lease2.AgentRunId, lease2.LeaseId, lease2.LeaseGeneration));
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(hb4, WsEnvelope.JsonOptions),
            WebSocketMessageType.Text, true, _timeout.Token);
        var thirdNotice = await ReceiveAsync(client);
        thirdNotice.Type.ShouldBe("WorkAvailable");
        thirdNotice.Payload.GetProperty("executionRequestId").GetGuid().ShouldBe(req3);
        var hb4Ack = await ReceiveAsync(client);
        hb4Ack.Type.ShouldBe("HeartbeatAck");
        hb4Ack.RequestId.ShouldBe("hb-4");
        hb4Ack.Payload.GetProperty("error").GetString().ShouldBeNull();
    }

    [Fact]
    public async Task Socket_drives_claim_grant_start_progress_and_completion()
    {
        using var client = Client();
        await AuthenticateAsync(client, _uri);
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
        await AuthenticateAsync(first, _uri);
        await ExchangeAsync(first, "Heartbeat", new { });
        await service.RequestCancelAsync(_seed.Instance.TeamId, lease.AgentRunId);
        (await ReceiveAsync(first)).Type.ShouldBe("CancelRequested");
        using var replacement = Client();
        await AuthenticateAsync(replacement, _uri);
        var push = await ReceiveAsync(replacement);
        push.Type.ShouldBe("CancelRequested");
        push.Payload.GetProperty("agentRunId").GetGuid().ShouldBe(lease.AgentRunId);
        var ack = await ExchangeAsync(replacement, "Reconcile", new ReconcileRequest(lease.AgentRunId, "session"));
        ack.GetProperty("lease").GetProperty("leaseGeneration").GetString().ShouldBe("2");
    }
}
