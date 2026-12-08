using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.Api.Infrastructure.Realtime;
using Qahwa.BuildingBlocks.DomainEvents;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.IntegrationTests.Support;
using Qahwa.Modules.Admin;
using Qahwa.Modules.Gaming;
using Qahwa.Modules.Notifications;
using Qahwa.Modules.Progression;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Phase 9 acceptance: persistent notifications (+SignalR), email OTP and password flows,
/// config-based admin endpoints, the daily bonus, and the room-invite trigger. Every test boots
/// the real Program against the disposable PostgreSQL 16 container.
/// </summary>
[Collection("postgres")]
public class Phase9IntegrationTests : IDisposable
{
    private const string DefaultPassword = "Phase9-P@ssw0rd-123";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly QahwaApiFactory _factory;

    public Phase9IntegrationTests(PostgresFixture postgres) =>
        _factory = new QahwaApiFactory(postgres.ConnectionString);

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _factory.Dispose();
    }

    // ---------------------------------------------------------------------
    // WS1: notifications + read contract
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Friend_request_and_accept_create_notifications_and_read_apis_work()
    {
        var alice = await RegisterAndLoginAsync("p9_nf_a");
        var bob = await RegisterAndLoginAsync("p9_nf_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var send = await aliceClient.PostAsJsonAsync(
            "/api/social/friends/requests", new { username = bob.Username });
        Assert.Equal(HttpStatusCode.Created, send.StatusCode);
        var request = (await send.Content.ReadFromJsonAsync<FriendRequestPayload>(JsonOptions))!;

        // The addressee receives exactly one FriendRequest (type 1) with the actor's username.
        var page = (await bobClient.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
        var incoming = Assert.Single(page.Items, n => n.Type == 1);
        Assert.Equal(alice.UserId, incoming.ActorId);
        Assert.Equal(alice.Username, incoming.ActorUsername);
        Assert.Equal(request.Id, incoming.Payload.GetProperty("requestId").GetGuid());
        Assert.Equal(1, page.UnreadCount);

        // Self-notification is never created: the requester has no type 1 row.
        var alicePage = (await aliceClient.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
        Assert.DoesNotContain(alicePage.Items, n => n.Type == 1);

        // read-all answers 200 { updated } and zeroes the unread count.
        var readAll = await bobClient.PostAsync("/api/notifications/read-all", null);
        Assert.Equal(HttpStatusCode.OK, readAll.StatusCode);
        var readAllBody = (await readAll.Content.ReadFromJsonAsync<NotificationReadAllDto>(JsonOptions))!;
        Assert.Equal(1, readAllBody.Updated);

        var unread = (await bobClient.GetFromJsonAsync<NotificationUnreadCountDto>(
            "/api/notifications/unread-count", JsonOptions))!;
        Assert.Equal(0, unread.Count);

        // Mark-read is idempotent and owner-scoped (cross-user access is a 404).
        Assert.Equal(HttpStatusCode.NoContent,
            (await bobClient.PostAsync($"/api/notifications/{incoming.Id}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await bobClient.PostAsync($"/api/notifications/{incoming.Id}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await aliceClient.PostAsync($"/api/notifications/{incoming.Id}/read", null)).StatusCode);

        // Accepting notifies the original requester (type 2, actor = addressee).
        var accept = await bobClient.PostAsync($"/api/social/friends/requests/{request.Id}/accept", null);
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);

        var accepted = (await aliceClient.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
        var friendAccepted = Assert.Single(accepted.Items, n => n.Type == 2);
        Assert.Equal(bob.UserId, friendAccepted.ActorId);
        Assert.Equal(bob.Username, friendAccepted.ActorUsername);
    }

    [Fact]
    public async Task Notification_created_is_pushed_to_the_user_group_post_commit()
    {
        var alice = await RegisterAndLoginAsync("p9_rt_a");
        var bob = await RegisterAndLoginAsync("p9_rt_b");
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        await using var hub = CreateHubConnection(alice.AccessToken);
        var created = new TaskCompletionSource<NotificationCreatedPush>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<NotificationCreatedPush>("notificationCreated", push => created.TrySetResult(push));
        await hub.StartAsync();
        await WaitForUserGroupAsync(hub, alice.UserId);

        var send = await bobClient.PostAsJsonAsync(
            "/api/social/friends/requests", new { username = alice.Username });
        Assert.Equal(HttpStatusCode.Created, send.StatusCode);

        var push = await created.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((short)NotificationType.FriendRequest, push.Type);
        Assert.Equal(bob.UserId, push.ActorId);
        Assert.Equal(bob.Username, push.ActorUsername);
        Assert.Equal(1, push.UnreadCount);
    }

    [Fact]
    public async Task Match_ended_and_level_up_events_create_result_and_level_notifications()
    {
        var alice = await RegisterAndLoginAsync("p9_mt_a");
        var bob = await RegisterAndLoginAsync("p9_mt_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var roomId = Guid.CreateVersion7();
        var matchId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        db.GameRooms.Add(new GameRoom
        {
            Id = roomId,
            RoomCode = "P9" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            GameType = GameType.Chess,
            Visibility = RoomVisibility.Private,
            Status = RoomStatus.Completed,
            HostUserId = alice.UserId,
            MaxPlayers = 2,
            Settings = "{}", // no settlement bridge: notification falls back to the event outcome
            ExpiresAt = now.AddHours(1),
            CreatedAt = now.AddMinutes(-10),
        });
        db.GameMatches.Add(new GameMatch
        {
            Id = matchId,
            RoomId = roomId,
            GameType = GameType.Chess,
            PlayerOneId = alice.UserId,
            PlayerTwoId = bob.UserId,
            Status = MatchStatus.Completed,
            CurrentTurnUserId = null,
            MoveCount = 12,
            IsSettled = false,
            StartedAt = now.AddMinutes(-5),
            EndedAt = now,
        });
        await db.SaveChangesAsync();

        var publisher = scope.ServiceProvider.GetRequiredService<IDomainEventPublisher>();
        await publisher.PublishAsync(new MatchEndedDomainEvent(
            matchId, roomId, alice.UserId, (short)TerminationReason.Checkmate, DateTimeOffset.UtcNow));

        foreach (var client in new[] { aliceClient, bobClient })
        {
            var page = (await client.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
            var result = Assert.Single(page.Items, n => n.Type == 4);
            Assert.Equal(matchId, result.Payload.GetProperty("matchId").GetGuid());
            Assert.Equal(alice.UserId, result.Payload.GetProperty("winnerUserId").GetGuid());
            Assert.False(result.Payload.GetProperty("isDraw").GetBoolean());
        }

        await publisher.PublishAsync(new LevelUpDomainEvent(
            bob.UserId, 1, 2, "Visitor", DateTimeOffset.UtcNow));

        var bobPage = (await bobClient.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
        var levelUp = Assert.Single(bobPage.Items, n => n.Type == 5);
        Assert.Equal(1, levelUp.Payload.GetProperty("oldLevel").GetInt32());
        Assert.Equal(2, levelUp.Payload.GetProperty("newLevel").GetInt32());
        Assert.Equal("Visitor", levelUp.Payload.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Room_invite_publishes_a_game_invite_notification_and_respects_guards()
    {
        var alice = await RegisterAndLoginAsync("p9_inv_a");
        var bob = await RegisterAndLoginAsync("p9_inv_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var create = await aliceClient.PostAsJsonAsync("/api/rooms", new { gameType = 1, visibility = 0 });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var room = (await create.Content.ReadFromJsonAsync<RoomPayload>(JsonOptions))!;

        var invite = await aliceClient.PostAsJsonAsync(
            $"/api/rooms/{room.Id}/invite", new { username = bob.Username });
        Assert.Equal(HttpStatusCode.Accepted, invite.StatusCode);

        var bobPage = (await bobClient.GetFromJsonAsync<NotificationPageDto>("/api/notifications", JsonOptions))!;
        var inviteNotification = Assert.Single(bobPage.Items, n => n.Type == 3);
        Assert.Equal(alice.UserId, inviteNotification.ActorId);
        Assert.Equal(room.Id, inviteNotification.Payload.GetProperty("roomId").GetGuid());
        Assert.Equal(room.RoomCode, inviteNotification.Payload.GetProperty("roomCode").GetString());

        // Guards: self, unknown, then already-in-room after joining by code.
        Assert.Equal(HttpStatusCode.BadRequest, (await aliceClient.PostAsJsonAsync(
            $"/api/rooms/{room.Id}/invite", new { username = alice.Username })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await aliceClient.PostAsJsonAsync(
            $"/api/rooms/{room.Id}/invite", new { username = "p9_nobody" })).StatusCode);

        var join = await bobClient.PostAsJsonAsync("/api/rooms/join", new { roomCode = room.RoomCode });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);

        var already = await aliceClient.PostAsJsonAsync(
            $"/api/rooms/{room.Id}/invite", new { username = bob.Username });
        Assert.Equal(HttpStatusCode.Conflict, already.StatusCode);
        Assert.Equal("ALREADY_IN_ROOM", await ReadCodeAsync(already));
    }

    // ---------------------------------------------------------------------
    // WS2: OTP + password
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Email_verification_enforces_cooldown_attempt_lockout_and_confirms_once()
    {
        var alice = await RegisterAndLoginAsync("p9_otp");
        using var client = CreateAuthedClient(alice.AccessToken);

        var first = await client.PostAsync("/api/auth/verification/email/request", null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var code = CapturingEmailSender.Instance.LatestCode(alice.Email);
        Assert.NotNull(code);

        // 60-second resend cooldown.
        var second = await client.PostAsync("/api/auth/verification/email/request", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("OTP_RESEND_COOLDOWN", await ReadCodeAsync(second));

        // Five wrong attempts revoke the live code.
        for (var i = 0; i < 5; i++)
        {
            var wrong = await client.PostAsJsonAsync(
                "/api/auth/verification/email/confirm", new { code = "000000" });
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Equal("OTP_INVALID", await ReadCodeAsync(wrong));
        }

        // The correct code no longer works once revoked.
        var revoked = await client.PostAsJsonAsync(
            "/api/auth/verification/email/confirm", new { code });
        Assert.Equal(HttpStatusCode.BadRequest, revoked.StatusCode);
        Assert.Equal("OTP_INVALID", await ReadCodeAsync(revoked));

        // A fresh code can be issued (no active row remains) and confirms exactly once.
        var third = await client.PostAsync("/api/auth/verification/email/request", null);
        Assert.Equal(HttpStatusCode.Accepted, third.StatusCode);
        var freshCode = CapturingEmailSender.Instance.LatestCode(alice.Email);
        Assert.NotNull(freshCode);

        var confirm = await client.PostAsJsonAsync(
            "/api/auth/verification/email/confirm", new { code = freshCode });
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions);
        Assert.True(me.GetProperty("emailVerified").GetBoolean());

        // Already verified: a new request is a 200 no-op.
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsync("/api/auth/verification/email/request", null)).StatusCode);
    }

    [Fact]
    public async Task Password_forgot_is_anti_enumeration_and_reset_revokes_every_session()
    {
        var alice = await RegisterAndLoginAsync("p9_fgt");
        using var original = CreateAuthedClient(alice.AccessToken);

        // Unknown identifier still answers 202 (no account-existence oracle).
        var unknown = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/password/forgot", new { identifier = "p9_no_such_user" });
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);

        var forgot = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/password/forgot", new { identifier = alice.Username });
        Assert.Equal(HttpStatusCode.Accepted, forgot.StatusCode);
        var code = CapturingEmailSender.Instance.LatestCode(alice.Email);
        Assert.NotNull(code);

        const string newPassword = "Reset-P@ssw0rd-456";
        var reset = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/password/forgot/confirm",
            new { identifier = alice.Username, code, newPassword });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        // Old session and refresh token were revoked; the old password no longer works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await original.GetAsync("/api/auth/me")).StatusCode);

        var oldLogin = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/login", new { identifier = alice.Username, password = DefaultPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var newLogin = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/login", new { identifier = alice.Username, password = newPassword });
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
    }

    [Fact]
    public async Task Authenticated_password_change_keeps_the_current_session_and_revokes_the_others()
    {
        var alice = await RegisterAndLoginAsync("p9_chg");
        var second = await LoginAsync(alice.Username, DefaultPassword);
        using var current = CreateAuthedClient(alice.AccessToken);
        using var other = CreateAuthedClient(second.AccessToken);

        var wrong = await current.PostAsJsonAsync(
            "/api/auth/password/change",
            new { currentPassword = "not-the-password", newPassword = "Changed-P@ssw0rd-789" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("INVALID_CURRENT_PASSWORD", await ReadCodeAsync(wrong));

        var change = await current.PostAsJsonAsync(
            "/api/auth/password/change",
            new { currentPassword = DefaultPassword, newPassword = "Changed-P@ssw0rd-789" });
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/me")).StatusCode);

        var login = await _factory.CreateClient().PostAsJsonAsync(
            "/api/auth/login", new { identifier = alice.Username, password = "Changed-P@ssw0rd-789" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    // ---------------------------------------------------------------------
    // WS3: admin
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Admin_policy_blocks_non_admins_and_allows_configured_usernames()
    {
        var alice = await RegisterAndLoginAsync("p9_adm_u");
        var admin = await EnsureAdminSessionAsync();
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var adminClient = CreateAuthedClient(admin.AccessToken);

        Assert.Equal(HttpStatusCode.Forbidden, (await aliceClient.GetAsync("/api/admin/stats")).StatusCode);

        var statsResponse = await adminClient.GetAsync("/api/admin/stats");
        Assert.Equal(HttpStatusCode.OK, statsResponse.StatusCode);
        var stats = (await statsResponse.Content.ReadFromJsonAsync<AdminStatsDto>(JsonOptions))!;
        Assert.True(stats.Users >= 2);
        Assert.True(stats.UnsettledMatches >= 0);

        // Search finds the target and reflects the force-verified email.
        var search = (await adminClient.GetFromJsonAsync<AdminUserPageDto>(
            $"/api/admin/users?query={alice.Username}", JsonOptions))!;
        var target = Assert.Single(search.Items, u => u.Id == alice.UserId);
        Assert.False(target.EmailVerified);

        Assert.Equal(HttpStatusCode.NotFound,
            (await adminClient.PostAsync($"/api/admin/users/{Guid.CreateVersion7()}/verify-email", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await adminClient.PostAsync($"/api/admin/users/{alice.UserId}/verify-email", null)).StatusCode);

        var verified = (await adminClient.GetFromJsonAsync<AdminUserPageDto>(
            $"/api/admin/users?query={alice.Username}", JsonOptions))!;
        Assert.True(Assert.Single(verified.Items, u => u.Id == alice.UserId).EmailVerified);
    }

    [Fact]
    public async Task Admin_xp_adjustment_writes_the_ledger_and_guards_negative_balances()
    {
        var alice = await RegisterAndLoginAsync("p9_xp_t");
        var admin = await EnsureAdminSessionAsync();
        using var adminClient = CreateAuthedClient(admin.AccessToken);

        var award = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{alice.UserId}/xp",
            new { delta = 100, reason = "phase 9 integration test" });
        Assert.Equal(HttpStatusCode.OK, award.StatusCode);
        var adjusted = (await award.Content.ReadFromJsonAsync<AdminXpAdjustResponse>(JsonOptions))!;
        Assert.Equal(100, adjusted.TotalXp);
        Assert.Equal(2, adjusted.PlayerLevel);
        Assert.Equal(100, adjusted.XpDelta);

        using (var scope = _factory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
            var ledger = await db.XpTransactions.AsNoTracking()
                .SingleAsync(t => t.UserId == alice.UserId && t.SourceType == XpSourceType.AdminAdjustment);
            Assert.Equal(100, ledger.XpDelta);
            Assert.Equal(100, ledger.XpAfter);
            Assert.Null(ledger.MatchId);
        }

        var negative = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{alice.UserId}/xp",
            new { delta = -1000, reason = "would go negative" });
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        Assert.Equal("INSUFFICIENT_XP", await ReadCodeAsync(negative));

        Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{alice.UserId}/xp", new { delta = 0, reason = "zero" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{Guid.CreateVersion7()}/xp", new { delta = 10, reason = "unknown" })).StatusCode);
    }

    // ---------------------------------------------------------------------
    // WS4: daily bonus
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Daily_bonus_awards_once_per_utc_day_and_replays_as_conflict()
    {
        var alice = await RegisterAndLoginAsync("p9_day");
        using var client = CreateAuthedClient(alice.AccessToken);

        var first = await client.PostAsync("/api/progression/daily-bonus", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var awarded = (await first.Content.ReadFromJsonAsync<DailyBonusDto>(JsonOptions))!;
        Assert.Equal(25, awarded.XpAwarded);
        Assert.Equal(25, awarded.TotalXp);
        Assert.Equal(1, awarded.PlayerLevel);
        Assert.Equal(DateTime.UtcNow.Date.AddDays(1), awarded.NextAvailableAt);

        var second = await client.PostAsync("/api/progression/daily-bonus", null);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var conflict = await second.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("ALREADY_CLAIMED", conflict.GetProperty("code").GetString());
        Assert.True(conflict.TryGetProperty("nextAvailableAt", out _));

        var transactions = (await client.GetFromJsonAsync<List<XpTransactionDto>>(
            "/api/progression/me/transactions", JsonOptions))!;
        var bonus = Assert.Single(transactions);
        Assert.Equal(XpSourceType.DailyBonus, bonus.SourceType);
        Assert.Equal(25, bonus.XpDelta);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private async Task<Session> RegisterAndLoginAsync(string username, string? password = null)
    {
        password ??= DefaultPassword;
        var email = $"{username}@phase9.test";

        using var client = _factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            username,
            displayName = username,
            email,
            password,
        });
        Assert.True(register.IsSuccessStatusCode,
            $"register failed: {(int)register.StatusCode} {await register.Content.ReadAsStringAsync()}");
        var user = (await register.Content.ReadFromJsonAsync<UserSummaryPayload>(JsonOptions))!;

        var login = await client.PostAsJsonAsync("/api/auth/login", new { identifier = username, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var pair = (await login.Content.ReadFromJsonAsync<TokenPairPayload>(JsonOptions))!;

        return new Session(user.Id, username, email, pair.AccessToken, pair.SessionId);
    }

    /// <summary>
    /// The configured admin username is shared by every test in the collection, so create it on
    /// first use and log in on later uses (the container is shared, not per test).
    /// </summary>
    private async Task<Session> EnsureAdminSessionAsync()
    {
        using var client = _factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            username = Phase9Admin.Username,
            displayName = Phase9Admin.Username,
            email = $"{Phase9Admin.Username}@phase9.test",
            password = Phase9Admin.Password,
        });

        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = Phase9Admin.Username,
            password = Phase9Admin.Password,
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var pair = (await login.Content.ReadFromJsonAsync<TokenPairPayload>(JsonOptions))!;

        if (register.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict)
        {
            return new Session(pair.User.Id, Phase9Admin.Username,
                $"{Phase9Admin.Username}@phase9.test", pair.AccessToken, pair.SessionId);
        }

        Assert.Fail($"admin registration failed: {(int)register.StatusCode} {await register.Content.ReadAsStringAsync()}");
        throw new InvalidOperationException();
    }

    private async Task<Session> LoginAsync(string username, string password)
    {
        using var client = _factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { identifier = username, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var pair = (await login.Content.ReadFromJsonAsync<TokenPairPayload>(JsonOptions))!;
        return new Session(pair.User.Id, username, $"{username}@phase9.test", pair.AccessToken, pair.SessionId);
    }

    private HttpClient CreateAuthedClient(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HubConnection CreateHubConnection(string accessToken)
    {
        var server = _factory.Server;
        var hubUrl = new Uri(server.BaseAddress, $"/hubs/qahwa?access_token={Uri.EscapeDataString(accessToken)}");
        return new HubConnectionBuilder()
            .AddJsonProtocol(o => o.PayloadSerializerOptions.PropertyNameCaseInsensitive = true)
            .WithUrl(hubUrl, options =>
            {
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();
    }

    private async Task WaitForUserGroupAsync(HubConnection hub, Guid userId)
    {
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<string>("connectionReady", _ => ready.TrySetResult("ok"));

        var hubContext = _factory.Services.GetRequiredService<IHubContext<QahwaHub>>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            await hubContext.Clients.Group($"user:{userId:D}").SendAsync("connectionReady", "ok");
            try { await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(200)); }
            catch (TimeoutException) { /* group join not observable yet; retry */ }
        }

        Assert.True(ready.Task.IsCompleted, "user group never became reachable within 5s");
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        return json.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private sealed record Session(Guid UserId, string Username, string Email, string AccessToken, Guid SessionId);
    private sealed record UserSummaryPayload(Guid Id, string Username);
    private sealed record TokenPairPayload(string AccessToken, string RefreshToken, Guid SessionId, UserSummaryPayload User);
    private sealed record FriendRequestPayload(Guid Id);
    private sealed record NotificationCreatedPush(
        Guid Id,
        short Type,
        Guid? ActorId,
        string? ActorUsername,
        JsonElement Payload,
        DateTime CreatedAt,
        int UnreadCount);
    private sealed record RoomPayload(Guid Id, string? RoomCode);
}
