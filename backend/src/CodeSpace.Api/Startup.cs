using System.Text.Json.Serialization;
using CodeSpace.Api.Extensions;
using CodeSpace.Api.Http;
using CodeSpace.Messages.Failures;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Workflows.Llm;
using CodeSpace.Api.Filters;
using CodeSpace.Api.Logging;
using CodeSpace.Core.Services.Credentials;
using CodeSpace.Core.Services.Health;
using CodeSpace.Core.Services.Health.Checks;
using CodeSpace.Core.Services.OutboundHttp;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Core.Settings;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace CodeSpace.Api;

public class Startup
{
    private IConfiguration Configuration { get; }
    private IWebHostEnvironment Environment { get; }

    public Startup(IConfiguration configuration, IWebHostEnvironment environment)
    {
        Configuration = configuration;
        Environment = environment;
    }

    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddControllers(opts => opts.Filters.Add<GlobalExceptionFilter>())
            .AddJsonOptions(opts =>
            {
                // Serialize / deserialize every enum as its string name (e.g. "GitLab" /
                // "Owner" / "Active"). Without this, the default behaviour is integer
                // ordinals — which breaks JSON round-trip with the SPA (TypeScript unions
                // expect strings) and turns "provider": "GitLab" into a 400 validation
                // error on the way in.
                opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

        // Persist the Data Protection key-ring in the shared Postgres under a stable application name, so every
        // API/worker pod shares ONE key-ring and decrypts the same credentials (without this, the default per-pod
        // ephemeral key-ring breaks credential decryption across replicas / restarts). See CodeSpaceDataProtection.
        services.AddCodeSpaceDataProtection();

        // k8s probe surface. /health/live (liveness) carries NO checks — it's 200 whenever the process is up and
        // the pipeline responds, so a transient DB blip doesn't trigger a pod RESTART. /health/ready (readiness)
        // runs the "ready"-tagged checks — here a DbContext ping — so a pod is pulled from the Service's endpoints
        // (stops receiving traffic) while its DB is unreachable, without being killed. Mapped anonymous below.
        //
        // /health is the report for a person or a script, not a probe: this process's build and role plus every check. The
        // three checks after the database are deployment facts that otherwise take a query or a shell on the pod to learn —
        // whether the credential refresh lock is exclusive across connections, whether git can carry a clone token, whether the
        // credential repair sweep is scheduled. They carry NO "ready" tag, so /health/ready is exactly what it was and none
        // of them can pull a pod from rotation or restart it: they degrade the report and say why.
        services.AddHealthChecks()
            .AddDbContextCheck<CodeSpaceDbContext>("db", tags: new[] { "ready" })
            .AddCheck<RefreshLockHealthCheck>(RefreshLockHealthCheck.Name)
            .AddCheck<GitVersionHealthCheck>(GitVersionHealthCheck.Name)
            .AddCheck<CredentialRepairSweepHealthCheck>(CredentialRepairSweepHealthCheck.Name);

        // CORS — only matters when the SPA calls the backend directly (VITE_API_URL=http://localhost:5099) rather
        // than through Vite's same-origin /api proxy. The policy, its origins setting and the Development-only
        // widening all live in CorsPolicyExtension.
        services.AddCorsPolicy(Configuration, Environment);

        services.AddOpenApi();
        services.AddHttpContextAccessor();
        // OAuth clients (GitHub / GitLab) and any future outbound HTTP consumer go through
        // IHttpClientFactory so we get proper socket lifecycle management + connection pool reuse.
        services.AddHttpClient();
        // Model reflection GETs an operator-supplied gateway with the decrypted key as a Bearer header, so it uses a
        // dedicated client with redirects DISABLED (a same-host https→http downgrade redirect would not strip the
        // header) and a tight timeout (an arbitrary gateway must never wedge the request thread on the 100s default).
        services.AddHttpClient(CodeSpace.Core.Services.Agents.ModelCredentials.Reflectors.LiteLLMOpenAIReflector.HttpClientName,
                c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        // The in-process LLM clients (Anthropic / OpenAI-wire) resolve their HttpClient by name. Without a dedicated
        // registration they fell to the bare default above — a 100s wall that GUILLOTINES a slow reasoning / long
        // generation, no connection-lifetime tuning, no transient resilience. Register the hardened, resilient named
        // clients (generous tunable budget + SocketsHttpHandler + retry/Retry-After) — shared with the resilience test.
        services.AddLlmHttpClients();
        // http.request sends to a URL that trigger text or an upstream model can write, so its client reaches only
        // public addresses or ones committed to OutboundHttp:AllowedInternalDestinations, checked on every redirect hop,
        // and a cross-origin redirect carries none of the author's headers. The allowlist is parsed here, at boot, so a
        // malformed entry stops the host instead of failing every http.request call.
        services.AddGuardedHttpClient(nameof(CodeSpace.Core.Services.Workflows.Nodes.Builtin.HttpRequestNode), Configuration);
        // Periodic background work is uniformly IRecurringJob (Rule 14) — there is deliberately no AddHostedService
        // here. A hosted service runs its own timer on EVERY pod including the public API, outside the mediator
        // pipeline and invisible to the dashboard; a recurring job runs only where a Hangfire server does (the Worker
        // role), gets UnitOfWork/logging middleware, and is inspectable + manually triggerable. The OAuth-state
        // janitor and the unrotated-bootstrap-password auditor both live in Jobs/RecurringJobs now.
        // Hangfire wiring. Storage (Postgres, own schema) + worker pool. The dashboard +
        // recurring-job registration happen in Configure() below via UseCodeSpaceHangfire
        // because RecurringJob.AddOrUpdate needs a live IServiceProvider.
        services.AddCodeSpaceHangfire(Configuration);

        // Graceful-shutdown drain budget. On SIGTERM (rolling update / scale-down) the host stops
        // fetching new background work and lets in-flight Hangfire jobs finish within this window
        // before exiting — so a deploy doesn't sever short jobs mid-flight (they'd otherwise be
        // re-claimed ~5 min later via the invisibility timeout). The deployment's grace period MUST
        // be >= this (k8s: terminationGracePeriodSeconds); long agent runs that exceed it are
        // recovered by the reconciler, not drained. Configured as Shutdown:DrainSeconds.
        services.Configure<HostOptions>(o => o.ShutdownTimeout = ShutdownSettings.ResolveDrainTimeout());

        services.AddAnonymousRateLimit();
        services.AddWebhookIngressRateLimit();

        services.AddCustomAuthentication(Configuration, Environment);
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        // First, so every line a request logs — routing's own and the https redirect's ahead of it included, and requests
        // only the fallback answers — names a bearer route by its template or masks the token's path segment, rather than
        // carrying the invitation, reset or callback token in its path (see BearerRouteLogging).
        app.UseBearerRouteLogging();
        app.UseSerilogRequestLogging(opts =>
        {
            opts.EnrichDiagnosticContext = (diag, ctx) =>
            {
                var teamId = ctx.Request.Headers[HeaderCurrentTeam.HeaderName].ToString();
                if (!string.IsNullOrEmpty(teamId)) diag.Set("TeamId", teamId);
            };
            // An invitation, reset or callback token in the path is logged as its route template, never verbatim.
            opts.GetMessageTemplateProperties = BearerRouteLogging.RequestCompletionProperties;
        });
        if (!env.IsDevelopment()) app.UseHttpsRedirection();
        app.UseRouting();
        // After routing so the limiter can see which endpoint was matched, before auth because the
        // surfaces it protects are the ones reached without a session.
        app.UseRateLimiter();
        // CORS must run BEFORE auth — browsers send the preflight OPTIONS unauthenticated,
        // and without this the CORS middleware can't write the Access-Control-Allow-* headers
        // before auth rejects the request.
        app.UseCors(CorsPolicyExtension.PolicyName);
        app.UseAgentInstanceWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();

        // Mount /hangfire dashboard (admin-only via HangfireDashboardAuthFilter) + register
        // every IRecurringJob with Hangfire's scheduler. MUST run after UseAuthentication
        // so the filter can read HttpContext.User.
        app.UseCodeSpaceHangfire(Configuration);

        // Once the host is serving: one line naming the build, role and git, and the refresh-lock self-test. Describes the pod; never
        // refuses it.
        app.ApplicationServices.GetRequiredService<BootPostureReporter>().ReportWhenStarted();

        app.UseEndpoints(endpoints =>
        {
            // k8s liveness/readiness probes — AllowAnonymous because the global FallbackPolicy requires auth and a
            // probe is unauthenticated. Live = process up (no checks); Ready = the "ready"-tagged checks (DB ping).
            endpoints.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
            endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();

            // The report, as JSON. Anonymous like the probes, so what anyone reads is the build, the role and each check's status; a
            // signed-in global Admin also reads each check's description and data (see HealthResponseWriter). Nothing an exception
            // message could carry is printed to either.
            endpoints.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = HealthResponseWriter.WriteAsync }).AllowAnonymous();

            endpoints.MapControllers();
            // if (env.IsDevelopment()) endpoints.MapOpenApi();

            // A path this server does not serve answers 404, not 401. The global FallbackPolicy
            // requires an authenticated user for any endpoint without an explicit [Authorize] --
            // deliberately -- and it applied to requests that matched NOTHING too, where the answer
            // is a lie: the request was refused for want of a route, not a session, and adding one
            // would not have helped. That cost a real diagnosis, an invite link built from a
            // misconfigured App:PublicBaseUrl pointed at this API instead of the SPA, so opening it
            // asked here for /invite/{token} -- a path only the SPA has -- and the 401 sent everyone
            // hunting a broken authorization rule on an endpoint that was already anonymous.
            //
            // A fallback ENDPOINT rather than middleware before UseAuthorization, because only the
            // endpoint form composes with branch middleware. Hangfire's dashboard is mounted by
            // app.Map (above, line ~124), which never registers an endpoint, so a middleware keyed
            // on "GetEndpoint() == null" would have swallowed /hangfire whole. Routing reaches this
            // only after every real endpoint AND every earlier branch has declined.
            endpoints.MapFallback(async context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;

                await context.Response.WriteAsJsonAsync(new Dictionary<string, object?>
                {
                    ["code"] = FailureCodes.NotFound,
                    ["message"] = $"This server has no {context.Request.Path.Value}. Check the host — the API and the web app are different origins."
                });
            }).AllowAnonymous();
        });
    }
}
