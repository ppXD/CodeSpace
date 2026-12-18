using System.Net;
using System.Text.Json;
using CodeSpace.Api.Http;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Core.Settings.CorsPolicy;
using CodeSpace.E2ETests.Infrastructure;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodeSpace.E2ETests.Boards;

/// <summary>
/// Full HTTP pipeline E2E tests (real ASP.NET routing, JWT auth, X-Team-Id tenancy, TeamPermissionBehavior RBAC,
/// GlobalExceptionFilter, MediatR TransactionalBehavior, and PostgreSQL) for the AI Board API surface:
/// - Viewer RBAC enforcement (403 on write &amp; /api/board-dispatch/*, 200 on read)
/// - Cross-team IDOR isolation (404 / 204 across Team A vs Team B)
/// - Full local-agent lease HTTP lifecycle (claim -> 204 empty -> card detail -> wrong token/owner 404 ->
///   heartbeat -> empty summary 400 -> deliver -> replay 409 -> delete board -> GET /cards 404).
/// </summary>
[Trait("Category", "E2E")]
[Trait("Surface", "Http")]
public sealed class BoardsApiE2ETests : IClassFixture<TaskLaunchApiFactory>
{
    private readonly TaskLaunchApiFactory _factory;
    private readonly TenantHarness _tenants;

    public BoardsApiE2ETests(TaskLaunchApiFactory factory)
    {
        _factory = factory;
        _tenants = new TenantHarness(factory);
    }

    [Fact]
    public async Task Viewer_can_read_boards_but_is_forbidden_from_all_board_and_dispatch_writes()
    {
        var member = await _tenants.AccountAsync();
        var viewer = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((member, TeamRole.Member), (viewer, TeamRole.Viewer));

        // Member creates a group + board.
        var createGroup = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", member, teamId, new { name = "Engineering" });
        createGroup.StatusCode.ShouldBe(HttpStatusCode.Created, await TenantHarness.DescribeAsync(createGroup));
        var groupId = ReadGuid(await createGroup.Content.ReadAsStringAsync(), "id");

        var createBoard = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", member, teamId, new { name = "Sprint 1" });
        createBoard.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(createBoard));
        var boardId = ReadGuid(await createBoard.Content.ReadAsStringAsync(), "id");

        var cardId = await SeedCardAsync(teamId, boardId, "RBAC test card", ["backend"], member);

        // Viewer CAN read all board GET endpoints.
        (await _tenants.SendAsync(HttpMethod.Get, "/api/board-groups", viewer, teamId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/board-groups/{groupId}", viewer, teamId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _tenants.SendAsync(HttpMethod.Get, "/api/boards", viewer, teamId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards", viewer, teamId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}", viewer, teamId)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Viewer is FORBIDDEN (403) on every board write & dispatch endpoint.
        (await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", viewer, teamId, new { name = "Nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{groupId}", viewer, teamId, new { name = "Nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/board-groups/{groupId}", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", viewer, teamId, new { name = "Nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{boardId}", viewer, teamId, new { name = "Nope" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/boards/{boardId}", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", viewer, teamId, new { clientInstanceId = "viewer-bot", labels = new[] { "backend" }, scope = "TeamPool" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{Guid.NewGuid()}/heartbeat", viewer, teamId, new { leaseToken = "tok" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{Guid.NewGuid()}/release", viewer, teamId, new { leaseToken = "tok" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{Guid.NewGuid()}/deliver", viewer, teamId, new { leaseToken = "tok", summary = "done" }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Cross_team_idor_returns_not_found_and_dispatch_never_crosses_teams()
    {
        var alice = await _tenants.AccountAsync();
        var bob = await _tenants.AccountAsync();
        var teamA = await _tenants.TeamAsync((alice, TeamRole.Owner));
        var teamB = await _tenants.TeamAsync((bob, TeamRole.Owner));

        var gRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", alice, teamA, new { name = "Team A Group" });
        gRes.StatusCode.ShouldBe(HttpStatusCode.Created);
        var groupId = ReadGuid(await gRes.Content.ReadAsStringAsync(), "id");

        var bRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", alice, teamA, new { name = "Team A Board" });
        bRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var boardId = ReadGuid(await bRes.Content.ReadAsStringAsync(), "id");

        var cardId = await SeedCardAsync(teamA, boardId, "Secret Team A task", ["frontend"], null);

        // Bob (Owner of Team B) tries to access Team A's group, board, cards, and card detail using Team B header -> 404 everywhere.
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/board-groups/{groupId}", bob, teamB)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{groupId}", bob, teamB, new { name = "Hijack" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/board-groups/{groupId}", bob, teamB)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{boardId}", bob, teamB, new { name = "Hijack" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/boards/{boardId}", bob, teamB)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards", bob, teamB)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}", bob, teamB)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Bob polling Team B dispatch gets 204 No Content (never claims Team A's TeamPool card).
        var bobClaim = await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", bob, teamB, new
        {
            clientInstanceId = "bob-local",
            labels = new[] { "frontend" },
            scope = "TeamPool",
            boardIds = new[] { boardId },
        });
        bobClaim.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Alice claims the card in Team A; Bob tries to heartbeat/deliver/release Alice's lease with the REAL token under Team B -> 404.
        var aliceClaim = await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", alice, teamA, new
        {
            clientInstanceId = "alice-local",
            labels = new[] { "frontend" },
            scope = "TeamPool",
        });
        aliceClaim.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(aliceClaim));
        using var claimDoc = JsonDocument.Parse(await aliceClaim.Content.ReadAsStringAsync());
        var leaseId = claimDoc.RootElement.GetProperty("lease").GetProperty("id").GetGuid();
        var leaseToken = claimDoc.RootElement.GetProperty("leaseToken").GetString()!;

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/heartbeat", bob, teamB, new { leaseToken }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/deliver", bob, teamB, new { leaseToken, summary = "stolen" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/release", bob, teamB, new { leaseToken }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Full_local_agent_http_lifecycle_enforces_token_owner_summary_and_deleted_board_404()
    {
        var alice = await _tenants.AccountAsync();
        var coworker = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((alice, TeamRole.Member), (coworker, TeamRole.Member));

        var gRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", alice, teamId, new { name = "Delivery" });
        gRes.StatusCode.ShouldBe(HttpStatusCode.Created);
        var groupId = ReadGuid(await gRes.Content.ReadAsStringAsync(), "id");

        var bRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", alice, teamId, new
        {
            name = "Backend",
            defaultCompletionPolicy = "ExternalConfirm",
            defaultLeaseTtlSeconds = 1800,
        });
        bRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var boardId = ReadGuid(await bRes.Content.ReadAsStringAsync(), "id");

        var cardId = await SeedCardAsync(teamId, boardId, "Implement payment webhook", ["backend"], alice);

        // 1. Claim lease -> 200 OK
        var claimRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", alice, teamId, new
        {
            clientInstanceId = "workstation-alice",
            agentName = "Local Agent",
            labels = new[] { "backend" },
            scope = "OwnerAssignedOnly",
        });
        claimRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(claimRes));
        using var claimDoc = JsonDocument.Parse(await claimRes.Content.ReadAsStringAsync());
        var leaseId = claimDoc.RootElement.GetProperty("lease").GetProperty("id").GetGuid();
        var leaseToken = claimDoc.RootElement.GetProperty("leaseToken").GetString()!;
        claimDoc.RootElement.GetProperty("card").GetProperty("id").GetGuid().ShouldBe(cardId);
        claimDoc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("InProgress");

        // 2. Second poll with no cards left -> 204 No Content
        var emptyRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", alice, teamId, new
        {
            clientInstanceId = "workstation-alice",
            labels = new[] { "backend" },
            scope = "OwnerAssignedOnly",
        });
        emptyRes.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // 3. GET /api/board-cards/{cardId} -> 200 with timeline containing Leased
        var detailRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}", alice, teamId);
        detailRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var detailDoc = JsonDocument.Parse(await detailRes.Content.ReadAsStringAsync()))
        {
            detailDoc.RootElement.GetProperty("timeline").EnumerateArray()
                .Any(e => e.GetProperty("eventType").GetString() == "Leased")
                .ShouldBeTrue();
        }

        // 4. Wrong token OR wrong owner in same team -> 404 Not Found (no oracle)
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/heartbeat", alice, teamId, new { leaseToken = "wrong-token" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/heartbeat", coworker, teamId, new { leaseToken }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 5. Valid heartbeat -> 200 OK
        var hbRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/heartbeat", alice, teamId, new { leaseToken, extendTtlSeconds = 900 });
        hbRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(hbRes));

        // 6. Deliver with whitespace summary -> 400 Bad Request
        var blankSummaryRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/deliver", alice, teamId, new { leaseToken, summary = "   " });
        blankSummaryRes.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 7. Deliver with valid summary + prUrl -> 200 OK (PendingReview under ExternalConfirm)
        var deliverRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/deliver", alice, teamId, new
        {
            leaseToken,
            summary = "Implemented webhook handler and tests",
            prUrl = "https://github.com/acme/repo/pull/42",
        });
        deliverRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(deliverRes));
        using (var delDoc = JsonDocument.Parse(await deliverRes.Content.ReadAsStringAsync()))
        {
            delDoc.RootElement.GetProperty("completedImmediately").GetBoolean().ShouldBeFalse();
            delDoc.RootElement.GetProperty("card").GetProperty("status").GetString().ShouldBe("PendingReview");
            delDoc.RootElement.GetProperty("card").GetProperty("prUrl").GetString().ShouldBe("https://github.com/acme/repo/pull/42");
        }

        // 8. Re-delivering closed lease -> 409 Conflict
        var replayRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/deliver", alice, teamId, new
        {
            leaseToken,
            summary = "Replay",
        });
        replayRes.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // 9. Delete board -> 204 No Content; subsequent GET /api/boards/{boardId}/cards and /api/board-cards/{cardId} -> 404
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/boards/{boardId}", alice, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards", alice, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}", alice, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Pagination_endpoints_headers_filters_and_undefined_enum_rejection_work_over_http()
    {
        var member = await _tenants.AccountAsync();
        var viewer = await _tenants.AccountAsync();
        var outsider = await _tenants.AccountAsync();
        var teamId = await _tenants.TeamAsync((member, TeamRole.Member), (viewer, TeamRole.Viewer));
        var otherTeamId = await _tenants.TeamAsync((outsider, TeamRole.Owner));

        var gRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", member, teamId, new { name = "Pagination Group" });
        gRes.StatusCode.ShouldBe(HttpStatusCode.Created);
        var groupId = ReadGuid(await gRes.Content.ReadAsStringAsync(), "id");

        // Undefined numeric defaultCompletionPolicy -> 400 Bad Request
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", member, teamId, new
        {
            name = "Invalid Policy",
            defaultCompletionPolicy = 999,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var bRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", member, teamId, new { name = "Paginated Board" });
        bRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var boardId = ReadGuid(await bRes.Content.ReadAsStringAsync(), "id");

        var seeded = new List<Guid>();
        seeded.Add(await SeedCardAsync(teamId, boardId, "First FE card", ["frontend"], null));
        seeded.Add(await SeedCardAsync(teamId, boardId, "Second BE card", ["backend"], null));
        seeded.Add(await SeedCardAsync(teamId, boardId, "Third BOTH card", ["frontend", "backend"], null));
        seeded.Add(await SeedCardAsync(teamId, boardId, "Fourth QA card", ["qa"], null));
        seeded.Add(await SeedCardAsync(teamId, boardId, "Fifth Ops card", ["ops"], null));

        // 1. Backwards-compatible GET /cards returns JSON array + X-Has-More / X-Next-Cursor headers.
        var arrayCollected = new List<Guid>();
        string? cursor = null;
        do
        {
            var url = $"/api/boards/{boardId}/cards?limit=2" + (cursor != null ? $"&cursor={Uri.EscapeDataString(cursor)}" : "");
            var res = await _tenants.SendAsync(HttpMethod.Get, url, viewer, teamId);
            res.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(res));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            doc.RootElement.ValueKind.ShouldBe(JsonValueKind.Array);
            foreach (var item in doc.RootElement.EnumerateArray())
                arrayCollected.Add(item.GetProperty("id").GetGuid());

            var hasMoreHeader = res.Headers.GetValues("X-Has-More").Single();
            if (hasMoreHeader == "true")
                cursor = res.Headers.GetValues("X-Next-Cursor").Single();
            else
                cursor = null;
        } while (cursor != null);
        arrayCollected.Count.ShouldBe(5);
        arrayCollected.Distinct().Count().ShouldBe(5);

        // 2. GET /cards/page returns { items, nextCursor, hasMore } and supports Viewer read + cross-team 404.
        var pageCollected = new List<Guid>();
        cursor = null;
        do
        {
            var url = $"/api/boards/{boardId}/cards/page?limit=2" + (cursor != null ? $"&cursor={Uri.EscapeDataString(cursor)}" : "");
            var res = await _tenants.SendAsync(HttpMethod.Get, url, viewer, teamId);
            res.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(res));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
                pageCollected.Add(item.GetProperty("id").GetGuid());

            var hasMore = doc.RootElement.GetProperty("hasMore").GetBoolean();
            cursor = doc.RootElement.GetProperty("nextCursor").ValueKind == JsonValueKind.String
                ? doc.RootElement.GetProperty("nextCursor").GetString()
                : null;
            if (hasMore) cursor.ShouldNotBeNullOrWhiteSpace();
            else cursor.ShouldBeNull();
        } while (cursor != null);
        pageCollected.Count.ShouldBe(5);
        pageCollected.Distinct().Count().ShouldBe(5);

        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page", outsider, otherTeamId))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 3. Server-side search (q) and labelMatch (any vs all).
        var qRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?q=First%20FE", viewer, teamId);
        qRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await qRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items").GetArrayLength().ShouldBe(1);

        var anyRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?labels=frontend&labels=backend&labelMatch=any", viewer, teamId);
        anyRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await anyRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items").GetArrayLength().ShouldBe(3);

        var allRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?labels=frontend&labels=backend&labelMatch=all", viewer, teamId);
        allRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await allRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items").GetArrayLength().ShouldBe(1);

        // 4. Malformed pagination / enum parameters -> 400 Bad Request.
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?cursor=not-valid", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?limit=0", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?limit=501", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?labelMatch=bogus", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?status=999", viewer, teamId))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", member, teamId, new
        {
            clientInstanceId = "bad-scope-bot",
            scope = 999,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 5. Partial label substring, Unicode label, and literal wildcard search work over HTTP before pagination.
        var specialId = await SeedCardAsync(teamId, boardId, "Plain untitled item", ["前端核心", "100%_a\\b"], null);
        var partialLabelRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?q=front", viewer, teamId);
        partialLabelRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await partialLabelRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items").GetArrayLength().ShouldBe(2); // First FE + Third BOTH

        var unicodeRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?q={Uri.EscapeDataString("前端")}", viewer, teamId);
        unicodeRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await unicodeRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid().ShouldBe(specialId);

        var percentRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards/page?q={Uri.EscapeDataString("%")}", viewer, teamId);
        percentRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await percentRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ShouldBe([specialId]);

        // 6. CORS over HTTP: allowed Origin receives Access-Control-Expose-Headers including X-Has-More & X-Next-Cursor
        //    (plus existing headers), enabling cross-origin pagination traversal; disallowed Origin is rejected by CORS.
        var allowedOrigin = AllowableCorsOriginsSetting.DevelopmentOrigins[0];
        var client = _tenants.Client();
        var corsCollected = new List<Guid>();
        string? corsCursor = null;
        do
        {
            var url = $"/api/boards/{boardId}/cards?limit=2" + (corsCursor != null ? $"&cursor={Uri.EscapeDataString(corsCursor)}" : "");
            using var req = _tenants.Request(HttpMethod.Get, url, viewer, teamId);
            req.Headers.Add("Origin", allowedOrigin);
            using var res = await client.SendAsync(req);
            res.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(res));

            res.Headers.GetValues("Access-Control-Allow-Origin").Single().ShouldBe(allowedOrigin);
            res.Headers.GetValues("Access-Control-Allow-Credentials").Single().ShouldBe("true");
            var exposed = res.Headers.GetValues("Access-Control-Expose-Headers")
                .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            exposed.ShouldContain(BoardCardsHttpHeaders.HasMore);
            exposed.ShouldContain(BoardCardsHttpHeaders.NextCursor);
            exposed.ShouldContain(HeaderCurrentTeam.HeaderName);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            foreach (var item in doc.RootElement.EnumerateArray())
                corsCollected.Add(item.GetProperty("id").GetGuid());

            // Simulate a cross-origin browser that can ONLY read exposed headers.
            var hasMore = exposed.Contains(BoardCardsHttpHeaders.HasMore)
                ? res.Headers.GetValues(BoardCardsHttpHeaders.HasMore).Single()
                : throw new InvalidOperationException("X-Has-More not exposed");
            if (hasMore == "true")
            {
                exposed.Contains(BoardCardsHttpHeaders.NextCursor).ShouldBeTrue();
                corsCursor = res.Headers.GetValues(BoardCardsHttpHeaders.NextCursor).Single();
            }
            else
            {
                res.Headers.Contains(BoardCardsHttpHeaders.NextCursor).ShouldBeFalse();
                corsCursor = null;
            }
        } while (corsCursor != null);

        corsCollected.Count.ShouldBe(6);
        corsCollected.Distinct().Count().ShouldBe(6);

        using (var evilReq = _tenants.Request(HttpMethod.Get, $"/api/boards/{boardId}/cards?limit=2", viewer, teamId))
        {
            evilReq.Headers.Add("Origin", "https://evil.example");
            using var evilRes = await client.SendAsync(evilReq);
            evilRes.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse("disallowed Origin must not receive CORS allow header");
            evilRes.Headers.Contains("Access-Control-Expose-Headers").ShouldBeFalse("disallowed Origin must not receive CORS expose header");
        }
    }

    [Fact]
    public async Task Reorder_boards_and_partial_board_update_enforce_rbac_tenancy_conflict_and_persistence_over_http()
    {
        var ownerA = await _tenants.AccountAsync();
        var viewerA = await _tenants.AccountAsync();
        var ownerB = await _tenants.AccountAsync();
        var teamA = await _tenants.TeamAsync((ownerA, TeamRole.Owner), (viewerA, TeamRole.Viewer));
        var teamB = await _tenants.TeamAsync((ownerB, TeamRole.Owner));

        var g1Res = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", ownerA, teamA, new { name = "Group 1" });
        g1Res.StatusCode.ShouldBe(HttpStatusCode.Created, await TenantHarness.DescribeAsync(g1Res));
        var group1Id = ReadGuid(await g1Res.Content.ReadAsStringAsync(), "id");

        var g2Res = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", ownerA, teamA, new { name = "Group 2" });
        g2Res.StatusCode.ShouldBe(HttpStatusCode.Created);
        var group2Id = ReadGuid(await g2Res.Content.ReadAsStringAsync(), "id");

        var b1Id = ReadGuid(await (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{group1Id}/boards", ownerA, teamA, new { name = "B1", description = "Initial desc" })).Content.ReadAsStringAsync(), "id");
        var b2Id = ReadGuid(await (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{group1Id}/boards", ownerA, teamA, new { name = "B2" })).Content.ReadAsStringAsync(), "id");
        var b3Id = ReadGuid(await (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{group1Id}/boards", ownerA, teamA, new { name = "B3" })).Content.ReadAsStringAsync(), "id");
        var otherGroupBoardId = ReadGuid(await (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{group2Id}/boards", ownerA, teamA, new { name = "Other" })).Content.ReadAsStringAsync(), "id");

        // 1. Viewer cannot reorder -> 403 Forbidden.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}/boards/order", viewerA, teamA, new { boardIds = new[] { b3Id, b1Id, b2Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // 2. Cross-team caller cannot reorder Group 1 -> 404 NotFound.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}/boards/order", ownerB, teamB, new { boardIds = new[] { b3Id, b1Id, b2Id } }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 3. Same-team cross-group board ID rejected -> 400 BadRequest.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}/boards/order", ownerA, teamA, new { boardIds = new[] { b1Id, otherGroupBoardId } }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 4. Valid reorder with matching expectedBoardIds -> 200 OK and persists on reload.
        var okRes = await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}/boards/order", ownerA, teamA, new
        {
            boardIds = new[] { b3Id, b1Id, b2Id },
            expectedBoardIds = new[] { b1Id, b2Id, b3Id },
        });
        okRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(okRes));
        using (var doc = JsonDocument.Parse(await okRes.Content.ReadAsStringAsync()))
            doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ShouldBe([b3Id, b1Id, b2Id]);

        var reloadRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/board-groups/{group1Id}", viewerA, teamA);
        reloadRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await reloadRes.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("boards").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ShouldBe([b3Id, b1Id, b2Id]);

        // 5. Stale expectedBoardIds -> 409 Conflict.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}/boards/order", ownerA, teamA, new
        {
            boardIds = new[] { b2Id, b1Id, b3Id },
            expectedBoardIds = new[] { b1Id, b2Id, b3Id },
        })).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // 6. Partial PUT /api/boards/{boardId}: Client A updates policy -> Client B renames without sending policy/description -> both preserved; explicit null clears description.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{b1Id}", ownerA, teamA, new { defaultCompletionPolicy = "OnDelivery" }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var renameRes = await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{b1Id}", ownerA, teamA, new { name = "B1 Renamed" });
        renameRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(renameRes));
        using (var doc = JsonDocument.Parse(await renameRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("name").GetString().ShouldBe("B1 Renamed");
            doc.RootElement.GetProperty("defaultCompletionPolicy").GetString().ShouldBe("OnDelivery");
            doc.RootElement.GetProperty("description").GetString().ShouldBe("Initial desc");
        }

        var clearDescRes = await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{b1Id}", ownerA, teamA, new { description = (string?)null });
        clearDescRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(clearDescRes));
        using (var doc = JsonDocument.Parse(await clearDescRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("name").GetString().ShouldBe("B1 Renamed");
            doc.RootElement.GetProperty("defaultCompletionPolicy").GetString().ShouldBe("OnDelivery");
            doc.RootElement.GetProperty("description").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // Explicit "name": null is rejected -> 400 BadRequest.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/boards/{b1Id}", ownerA, teamA, new { name = (string?)null }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Partial PUT /api/board-groups/{groupId}: rename preserves description, explicit null clears description, explicit null name -> 400.
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}", ownerA, teamA, new { description = "Group desc" }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var groupRenameRes = await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}", ownerA, teamA, new { name = "Group 1 Renamed" });
        groupRenameRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(groupRenameRes));
        using (var doc = JsonDocument.Parse(await groupRenameRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("name").GetString().ShouldBe("Group 1 Renamed");
            doc.RootElement.GetProperty("description").GetString().ShouldBe("Group desc");
        }
        var groupClearRes = await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}", ownerA, teamA, new { description = (string?)null });
        groupClearRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(groupClearRes));
        using (var doc = JsonDocument.Parse(await groupClearRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("name").GetString().ShouldBe("Group 1 Renamed");
            doc.RootElement.GetProperty("description").ValueKind.ShouldBe(JsonValueKind.Null);
        }
        (await _tenants.SendAsync(HttpMethod.Put, $"/api/board-groups/{group1Id}", ownerA, teamA, new { name = (string?)null }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 7. Extreme sortOrder rejected over HTTP -> 400 BadRequest.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{group1Id}/boards", ownerA, teamA, new { name = "BadOrder", sortOrder = int.MaxValue }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Board_dispatch_progress_and_card_events_sse_enforce_rbac_isolation_and_immediate_headers()
    {
        var memberA = await _tenants.AccountAsync();
        var viewerA = await _tenants.AccountAsync();
        var outsider = await _tenants.AccountAsync();
        var teamA = await _tenants.TeamAsync((memberA, TeamRole.Member), (viewerA, TeamRole.Viewer));
        var teamB = await _tenants.TeamAsync((outsider, TeamRole.Owner));

        var gRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", memberA, teamA, new { name = "SSE Group" });
        gRes.StatusCode.ShouldBe(HttpStatusCode.Created, await TenantHarness.DescribeAsync(gRes));
        var groupId = ReadGuid(await gRes.Content.ReadAsStringAsync(), "id");

        var bRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", memberA, teamA, new { name = "SSE Board" });
        bRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(bRes));
        var boardId = ReadGuid(await bRes.Content.ReadAsStringAsync(), "id");

        var cardId = await SeedCardAsync(teamA, boardId, "Live SSE progress card", ["frontend"], memberA);

        // Claim the card as memberA.
        var claimRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-dispatch/lease", memberA, teamA, new
        {
            clientInstanceId = "mac-sse-1",
            agentName = "SSE Demo Agent",
            labels = new[] { "frontend" },
            scope = "OwnerAssignedOnly",
        });
        claimRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(claimRes));
        Guid leaseId;
        string leaseToken;
        long claimedSeq;
        using (var claimDoc = JsonDocument.Parse(await claimRes.Content.ReadAsStringAsync()))
        {
            leaseId = claimDoc.RootElement.GetProperty("lease").GetProperty("id").GetGuid();
            leaseToken = claimDoc.RootElement.GetProperty("leaseToken").GetString()!;
            claimedSeq = claimDoc.RootElement.GetProperty("card").GetProperty("latestEventSequence").GetInt64();
            claimDoc.RootElement.GetProperty("card").GetProperty("lastAgentName").GetString().ShouldBe("SSE Demo Agent");
        }
        claimedSeq.ShouldBeGreaterThan(0);

        // 1. RBAC & IDOR on POST /progress and GET /events/stream BEFORE SSE headers are opened.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/progress", viewerA, teamA, new
        {
            leaseToken,
            messageMd = "viewer cannot report progress",
        })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/progress", outsider, teamB, new
        {
            leaseToken,
            messageMd = "foreign team cannot report progress",
        })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var outsiderStream = await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}/events/stream", outsider, teamA);
        outsiderStream.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        outsiderStream.Content.Headers.ContentType?.MediaType.ShouldNotBe("text/event-stream");

        var foreignTeamStream = await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}/events/stream", outsider, teamB);
        foreignTeamStream.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 2. Open SSE stream as Viewer on an IDLE card (?after=claimedSeq) — headers + `: connected` must arrive immediately (not wait 20s).
        using var streamCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = _tenants.Client();
        using var streamReq = _tenants.Request(HttpMethod.Get, $"/api/board-cards/{cardId}/events/stream?after={claimedSeq}", viewerA, teamA);
        using var streamRes = await client.SendAsync(streamReq, HttpCompletionOption.ResponseHeadersRead, streamCts.Token);

        streamRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        streamRes.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        await using var bodyStream = await streamRes.Content.ReadAsStreamAsync(streamCts.Token);
        using var reader = new StreamReader(bodyStream);

        // First line should be `: connected` flushed immediately.
        var firstLine = await reader.ReadLineAsync(streamCts.Token);
        firstLine.ShouldBe(": connected");

        // 3. Report live progress from local agent -> must arrive over the open SSE stream with string enum `actorType: "Agent"`.
        var progressRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/progress", memberA, teamA, new
        {
            leaseToken,
            messageMd = "Running **Vitest** suite...",
            phase = "testing",
            percent = 70,
        });
        progressRes.StatusCode.ShouldBe(HttpStatusCode.OK, await TenantHarness.DescribeAsync(progressRes));
        long progressSeq;
        using (var progDoc = JsonDocument.Parse(await progressRes.Content.ReadAsStringAsync()))
        {
            progressSeq = progDoc.RootElement.GetProperty("event").GetProperty("sequence").GetInt64();
            progDoc.RootElement.GetProperty("event").GetProperty("actorType").GetString().ShouldBe("Agent");
        }

        string? dataLine = null;
        string? eventLine = null;
        string? idLine = null;
        while (!streamCts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(streamCts.Token);
            if (line == null) break;
            if (line.StartsWith("id: ", StringComparison.Ordinal)) idLine = line;
            else if (line.StartsWith("event: ", StringComparison.Ordinal)) eventLine = line;
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                dataLine = line;
                break;
            }
        }

        idLine.ShouldBe($"id: {progressSeq}");
        eventLine.ShouldBe("event: Progress");
        dataLine.ShouldNotBeNull();
        using (var evDoc = JsonDocument.Parse(dataLine!["data: ".Length..]))
        {
            evDoc.RootElement.GetProperty("eventType").GetString().ShouldBe("Progress");
            evDoc.RootElement.GetProperty("actorType").GetString().ShouldBe("Agent");
            evDoc.RootElement.GetProperty("actorNameSnapshot").GetString().ShouldBe("SSE Demo Agent");
            evDoc.RootElement.GetProperty("bodyMd").GetString().ShouldBe("Running **Vitest** suite...");
        }

        streamCts.Cancel();

        // 4. Last-Event-ID resume skips already-seen events and receives only the next event.
        var progress2Res = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-dispatch/leases/{leaseId}/progress", memberA, teamA, new
        {
            leaseToken,
            messageMd = "Opening PR...",
            phase = "opening-pr",
            percent = 95,
        });
        progress2Res.StatusCode.ShouldBe(HttpStatusCode.OK);
        long progress2Seq;
        using (var prog2Doc = JsonDocument.Parse(await progress2Res.Content.ReadAsStringAsync()))
            progress2Seq = prog2Doc.RootElement.GetProperty("event").GetProperty("sequence").GetInt64();

        using var resumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var resumeReq = _tenants.Request(HttpMethod.Get, $"/api/board-cards/{cardId}/events/stream", viewerA, teamA);
        resumeReq.Headers.TryAddWithoutValidation("Last-Event-ID", progressSeq.ToString());
        using var resumeRes = await client.SendAsync(resumeReq, HttpCompletionOption.ResponseHeadersRead, resumeCts.Token);
        resumeRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var resumeBody = await resumeRes.Content.ReadAsStreamAsync(resumeCts.Token);
        using var resumeReader = new StreamReader(resumeBody);
        string? resumedData = null;
        while (!resumeCts.IsCancellationRequested)
        {
            var line = await resumeReader.ReadLineAsync(resumeCts.Token);
            if (line == null) break;
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                resumedData = line;
                break;
            }
        }
        resumedData.ShouldNotBeNull();
        using (var ev2Doc = JsonDocument.Parse(resumedData!["data: ".Length..]))
        {
            ev2Doc.RootElement.GetProperty("sequence").GetInt64().ShouldBe(progress2Seq);
            ev2Doc.RootElement.GetProperty("bodyMd").GetString().ShouldBe("Opening PR...");
        }
        resumeCts.Cancel();
    }

    [Fact]
    public async Task Board_manual_card_creation_enforces_rbac_team_isolation_single_mode_and_validation()
    {
        var memberA = await _tenants.AccountAsync();
        var viewerA = await _tenants.AccountAsync();
        var outsider = await _tenants.AccountAsync();
        var teamA = await _tenants.TeamAsync((memberA, TeamRole.Member), (viewerA, TeamRole.Viewer));
        var teamB = await _tenants.TeamAsync((outsider, TeamRole.Owner));

        var groupRes = await _tenants.SendAsync(HttpMethod.Post, "/api/board-groups", memberA, teamA, new { name = "Manual Cards Group" });
        groupRes.StatusCode.ShouldBe(HttpStatusCode.Created);
        var groupId = ReadGuid(await groupRes.Content.ReadAsStringAsync(), "id");

        var boardRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/board-groups/{groupId}/boards", memberA, teamA, new
        {
            name = "Manual Backlog",
            defaultCompletionPolicy = "ExternalConfirm",
        });
        boardRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var boardId = ReadGuid(await boardRes.Content.ReadAsStringAsync(), "id");

        // 1. Viewer lacks BoardsWrite -> 403 Forbidden.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", viewerA, teamA, new
        {
            title = "Viewer attempt",
        })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // 2. Non-member -> 403; foreign team -> 404 NotFound.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", outsider, teamA, new
        {
            title = "Outsider attempt",
        })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", outsider, teamB, new
        {
            title = "Foreign team attempt",
        })).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // 3. Member with BoardsWrite creates a single card with multiple labels, description, override policy,
        //    same-team repository, assignee, and a spoofed body boardId (must be ignored in favor of route boardId) -> 201 Created.
        var (repoAId, repoAFullPath) = await SeedRepositoryAsync(teamA, "board-web");
        var (repoBId, _) = await SeedRepositoryAsync(teamB, "foreign-secret");

        var createRes = await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            boardId = Guid.NewGuid(),
            title = "Implement manual card modal",
            descriptionMd = "## Details\nManually created from board UI",
            labels = new[] { "Frontend", "backend", "frontend" },
            completionPolicyOverride = "OnDelivery",
            repositoryId = repoAId,
            assigneeUserId = memberA,
        });
        createRes.StatusCode.ShouldBe(HttpStatusCode.Created, await TenantHarness.DescribeAsync(createRes));

        Guid cardId;
        using (var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            cardId = root.GetProperty("id").GetGuid();
            root.GetProperty("boardId").GetGuid().ShouldBe(boardId);
            root.GetProperty("cardNumber").GetInt32().ShouldBe(1);
            root.GetProperty("title").GetString().ShouldBe("Implement manual card modal");
            root.GetProperty("status").GetString().ShouldBe("PendingDispatch");
            root.GetProperty("completionPolicy").GetString().ShouldBe("OnDelivery");
            root.GetProperty("repositoryId").GetGuid().ShouldBe(repoAId);
            root.GetProperty("repositoryFullPath").GetString().ShouldBe(repoAFullPath);
            root.GetProperty("assigneeUserId").GetGuid().ShouldBe(memberA);
            root.GetProperty("splitBatchId").ValueKind.ShouldBe(JsonValueKind.Null);
            root.GetProperty("labels").EnumerateArray().Select(x => x.GetString()).ToArray().ShouldBe(["backend", "frontend"]);
        }
        createRes.Headers.Location?.ToString().ShouldBe($"/api/board-cards/{cardId}");

        // Confirm only ONE card exists on the board (never split across multiple labels) and timeline records User actor.
        var listRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/boards/{boardId}/cards", viewerA, teamA);
        listRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync()))
            listDoc.RootElement.GetArrayLength().ShouldBe(1);

        var detailRes = await _tenants.SendAsync(HttpMethod.Get, $"/api/board-cards/{cardId}", viewerA, teamA);
        detailRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var detailDoc = JsonDocument.Parse(await detailRes.Content.ReadAsStringAsync()))
        {
            var ev = detailDoc.RootElement.GetProperty("timeline")[0];
            ev.GetProperty("eventType").GetString().ShouldBe("Created");
            ev.GetProperty("actorType").GetString().ShouldBe("User");
            ev.GetProperty("actorId").GetGuid().ShouldBe(memberA);
        }

        // 4. Validation: blank title, oversized description, >32 labels, foreign assignee, real foreign repository, missing repository -> 400 BadRequest.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "   ",
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Huge body",
            descriptionMd = new string('a', BoardInputRules.CardDescriptionMaxLength + 1),
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Too many labels",
            labels = Enumerable.Range(1, BoardInputRules.MaxLabelsPerCard + 1).Select(i => $"lbl-{i}").ToArray(),
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Foreign assignee",
            assigneeUserId = outsider,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Regular Viewer lacks boards.write and cannot claim leases, so manual card creation rejects them with 400.
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Viewer assignee",
            assigneeUserId = viewerA,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // GET /api/teams/members reports effectivePermissions so the UI Assignee picker can exclude non-claimable Viewers.
        var membersRes = await _tenants.SendAsync(HttpMethod.Get, "/api/teams/members", memberA, teamA);
        membersRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var membersDoc = JsonDocument.Parse(await membersRes.Content.ReadAsStringAsync()))
        {
            var members = membersDoc.RootElement.EnumerateArray().ToList();
            var memberEntry = members.Single(m => m.GetProperty("userId").GetGuid() == memberA);
            var viewerEntry = members.Single(m => m.GetProperty("userId").GetGuid() == viewerA);
            memberEntry.GetProperty("effectivePermissions").EnumerateArray().Select(p => p.GetString()).ShouldContain(CodeSpace.Messages.Constants.TeamPermissions.BoardsWrite);
            viewerEntry.GetProperty("effectivePermissions").EnumerateArray().Select(p => p.GetString()).ShouldNotContain(CodeSpace.Messages.Constants.TeamPermissions.BoardsWrite);
        }

        // Deactivated regular Member (still holding TeamMembership.Role == Member) cannot be assigned and loses boards.write
        // in GET /api/teams/members; reactivating restores both effectivePermissions and card assignment eligibility.
        var tempMember = await _tenants.AccountAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            db.TeamMembership.Add(new TeamMembership
            {
                Id = Guid.NewGuid(),
                TeamId = teamA,
                UserId = tempMember,
                Role = TeamRole.Member,
                CreatedDate = DateTimeOffset.UtcNow,
                LastModifiedDate = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var u = await db.User.SingleAsync(x => x.Id == tempMember);
            u.DeactivatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var membersDeactivatedRes = await _tenants.SendAsync(HttpMethod.Get, "/api/teams/members", memberA, teamA);
        membersDeactivatedRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var membersDoc = JsonDocument.Parse(await membersDeactivatedRes.Content.ReadAsStringAsync()))
        {
            var deactivatedEntry = membersDoc.RootElement.EnumerateArray().Single(m => m.GetProperty("userId").GetGuid() == tempMember);
            deactivatedEntry.GetProperty("effectivePermissions").GetArrayLength().ShouldBe(0);
        }

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Deactivated member assignee",
            assigneeUserId = tempMember,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using (var scope = _factory.Services.CreateScope())
        {
            var boards = scope.ServiceProvider.GetRequiredService<IBoardService>();
            var reassignEx = await Should.ThrowAsync<BoardException>(() =>
                boards.AssignCardAsync(teamA, cardId, tempMember, BoardActor.Workflow(), CancellationToken.None));
            reassignEx.Kind.ShouldBe(CodeSpace.Messages.Failures.FailureKind.Invalid);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();
            var u = await db.User.SingleAsync(x => x.Id == tempMember);
            u.DeactivatedAt = null;
            await db.SaveChangesAsync();
        }

        var membersReactivatedRes = await _tenants.SendAsync(HttpMethod.Get, "/api/teams/members", memberA, teamA);
        membersReactivatedRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        using (var membersDoc = JsonDocument.Parse(await membersReactivatedRes.Content.ReadAsStringAsync()))
        {
            var reactivatedEntry = membersDoc.RootElement.EnumerateArray().Single(m => m.GetProperty("userId").GetGuid() == tempMember);
            reactivatedEntry.GetProperty("effectivePermissions").EnumerateArray().Select(p => p.GetString()).ShouldContain(CodeSpace.Messages.Constants.TeamPermissions.BoardsWrite);
        }

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Reactivated member assignee",
            assigneeUserId = tempMember,
        })).StatusCode.ShouldBe(HttpStatusCode.Created);

        using (var scope = _factory.Services.CreateScope())
        {
            var boards = scope.ServiceProvider.GetRequiredService<IBoardService>();
            var reassigned = await boards.AssignCardAsync(teamA, cardId, tempMember, BoardActor.Workflow(), CancellationToken.None);
            reassigned.AssigneeUserId.ShouldBe(tempMember);
        }

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Real foreign repo",
            repositoryId = repoBId,
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "Missing repo",
            repositoryId = Guid.NewGuid(),
        })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // 5. Soft-deleted board rejects card creation with 404.
        (await _tenants.SendAsync(HttpMethod.Delete, $"/api/boards/{boardId}", memberA, teamA))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _tenants.SendAsync(HttpMethod.Post, $"/api/boards/{boardId}/cards", memberA, teamA, new
        {
            title = "After delete",
        })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private async Task<Guid> SeedCardAsync(Guid teamId, Guid boardId, string title, string[] labels, Guid? assigneeUserId)
    {
        using var scope = _factory.Services.CreateScope();
        var boards = scope.ServiceProvider.GetRequiredService<IBoardService>();
        var created = await boards.CreateCardAsync(teamId, new CreateBoardCardInput
        {
            BoardId = boardId,
            Title = title,
            Labels = labels,
            SplitMode = "single",
            AssigneeUserId = assigneeUserId,
        }, BoardActor.Workflow(), CancellationToken.None);
        return created.Card.Id;
    }

    private async Task<(Guid Id, string FullPath)> SeedRepositoryAsync(Guid teamId, string name)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CodeSpaceDbContext>();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var instanceId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        var fullPath = $"acme/{name}-{suffix}";

        db.ProviderInstance.Add(new ProviderInstance
        {
            Id = instanceId,
            TeamId = teamId,
            Provider = ProviderKind.GitHub,
            DisplayName = "GH",
            BaseUrl = $"https://gh-{suffix}.local",
            CreatedBy = SystemUsers.SeederId,
            LastModifiedBy = SystemUsers.SeederId,
        });
        db.Repository.Add(new Repository
        {
            Id = repoId,
            TeamId = teamId,
            ProviderInstanceId = instanceId,
            ExternalId = $"ext-{suffix}",
            NamespacePath = "acme",
            Name = name,
            FullPath = fullPath,
            WebUrl = $"https://gh.local/{fullPath}",
            CreatedBy = SystemUsers.SeederId,
            LastModifiedBy = SystemUsers.SeederId,
        });

        await db.SaveChangesAsync();
        return (repoId, fullPath);
    }

    private static Guid ReadGuid(string json, string propertyName)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(propertyName).GetGuid();
    }
}
