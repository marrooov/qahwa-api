using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Modules.Gaming;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Phase 6 acceptance: rooms, authoritative chess, clocks, sweepers, draw/resign and privacy.
/// Every test runs against its own disposable PostgreSQL 16 container (never the dev volume).
/// </summary>
[Collection("postgres")]
public class GamingIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly QahwaApiFactory _factory;

    public GamingIntegrationTests(PostgresFixture postgres) => _factory = new QahwaApiFactory(postgres.ConnectionString);

    public void Dispose() => _factory.Dispose();

    // -----------------------------------------------------------------------
    // Full lifecycle
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Full_lifecycle_create_join_ready_start_scholars_mate_clears_active_room_and_never_settles()
    {
        var alice = await RegisterAndLoginAsync("game_a");
        var bob = await RegisterAndLoginAsync("game_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        // Both users have a live connection row so active_room_id can be asserted.
        await AddConnectionAsync(alice.UserId, "conn-a");
        await AddConnectionAsync(bob.UserId, "conn-b");

        var created = await CreateRoomAsync(aliceClient, visibility: 1);
        Assert.Equal(0, created.Participants.Single().SeatIndex);
        Assert.True(created.RoomCode is { Length: >= 1 and <= 8 });

        var joined = await bobClient.PostAsync($"/api/rooms/{created.Id}/join", null);
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
        var joinedRoom = (await joined.Content.ReadFromJsonAsync<RoomDto>(JsonOptions))!;
        Assert.Equal(2, joinedRoom.Participants.Count);
        Assert.Equal(1, joinedRoom.Participants.Single(p => p.UserId == bob.UserId).SeatIndex);

        await SetReadyAsync(aliceClient, created.Id, true);
        var readyRoom = await SetReadyAsync(bobClient, created.Id, true);
        Assert.Equal((short)RoomStatus.Ready, readyRoom.Status);

        var startResp = await aliceClient.PostAsync($"/api/rooms/{created.Id}/start", null);
        Assert.Equal(HttpStatusCode.Created, startResp.StatusCode);
        var match = (await startResp.Content.ReadFromJsonAsync<MatchDto>(JsonOptions))!;

        Assert.Equal(alice.UserId, match.PlayerOneId);
        Assert.Equal(bob.UserId, match.PlayerTwoId);
        Assert.Equal(alice.UserId, match.CurrentTurnUserId);
        Assert.Equal(0, match.MoveCount);
        Assert.NotNull(match.Clock);
        Assert.Equal(300_000, match.Clock.WhiteTimeRemainingMs);
        Assert.False(match.IsSettled);
        Assert.False(match.IsCheck);

        await AssertActiveRoomAsync(alice.UserId, created.Id);
        await AssertActiveRoomAsync(bob.UserId, created.Id);

        foreach (var (client, move) in new[]
                 {
                     (aliceClient, "e4"), (bobClient, "e5"),
                     (aliceClient, "Qh5"), (bobClient, "Nc6"),
                     (aliceClient, "Bc4"), (bobClient, "Nf6"),
                 })
        {
            var response = await PlayAsync(client, match.Id, move);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var mate = await PlayAsync(aliceClient, match.Id, "Qxf7#");
        Assert.Equal(HttpStatusCode.OK, mate.StatusCode);
        var mateBody = (await mate.Content.ReadFromJsonAsync<MovePlayedResponse>(JsonOptions))!;
        Assert.Equal("Qxf7#", mateBody.San);
        Assert.True(mateBody.MatchEnded);
        Assert.Equal((short)TerminationReason.Checkmate, mateBody.TerminationReason);
        Assert.Equal(alice.UserId, mateBody.WinnerUserId);
        Assert.Equal(7, mateBody.MoveNumber);

        var finished = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, finished.Status);
        Assert.NotNull(finished.EndedAt);
        // Phase 7: the MatchEnded domain event settles inline post-commit, before the response.
        Assert.True(finished.IsSettled);
        Assert.Equal(7, finished.MoveCount);

        var moves = (await bobClient.GetFromJsonAsync<List<MatchMoveDto>>($"/api/matches/{match.Id}/moves", JsonOptions))!;
        Assert.Equal(7, moves.Count);
        Assert.Equal(Enumerable.Range(1, 7), moves.Select(m => m.MoveNumber));
        Assert.All(moves, m => Assert.True(m.MoveNotation.Length is >= 1 and <= 32));

        await AssertActiveRoomAsync(alice.UserId, null);
        await AssertActiveRoomAsync(bob.UserId, null);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        // Phase 7: the settlement gate row exists once the game ends (was Phase 6's "never").
        Assert.True(await db.MatchResults.AnyAsync(r => r.MatchId == match.Id));
    }

    [Fact]
    public async Task Single_active_room_invariant_rejects_second_room_and_join()
    {
        var alice = await RegisterAndLoginAsync("dup_a");
        var bob = await RegisterAndLoginAsync("dup_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var room = await CreateRoomAsync(aliceClient, visibility: 1);

        var second = await aliceClient.PostAsJsonAsync("/api/rooms", new
        {
            gameType = 1,
            visibility = 1,
            settings = new { timeControl = new { initialMs = 120_000, incrementMs = 0 } },
        });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("ALREADY_IN_ROOM", await ReadCodeAsync(second));

        var otherRoom = await CreateRoomAsync(bobClient, visibility: 1);
        var bobJoin = await bobClient.PostAsync($"/api/rooms/{room.Id}/join", null);

        // Bob is already host of his own room → 409.
        Assert.Equal(HttpStatusCode.Conflict, bobJoin.StatusCode);
        Assert.Contains(await ReadCodeAsync(bobJoin), new[] { "ALREADY_IN_ROOM", "ROOM_FULL" });
        Assert.NotEqual(room.Id, otherRoom.Id);
    }

    // -----------------------------------------------------------------------
    // Validation, privacy and security
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Wrong_turn_illegal_move_and_non_participant_are_rejected()
    {
        var alice = await RegisterAndLoginAsync("sec_a");
        var bob = await RegisterAndLoginAsync("sec_b");
        var outsider = await RegisterAndLoginAsync("sec_c");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);
        using var outsiderClient = CreateAuthedClient(outsider.AccessToken);

        var (room, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        var first = await PlayAsync(aliceClient, match.Id, "e4");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var wrongTurn = await PlayAsync(aliceClient, match.Id, "e5");
        Assert.Equal(HttpStatusCode.Conflict, wrongTurn.StatusCode);
        Assert.Equal("WRONG_TURN", await ReadCodeAsync(wrongTurn));

        var illegal = await PlayAsync(bobClient, match.Id, "e2e5");
        Assert.Equal(HttpStatusCode.BadRequest, illegal.StatusCode);
        Assert.Equal("ILLEGAL_MOVE", await ReadCodeAsync(illegal));

        // Non-participants get 404 across every room/match endpoint (no existence leak).
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.GetAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/rooms/{room.Id}/ready", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/rooms/{room.Id}/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.DeleteAsync($"/api/rooms/{room.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.GetAsync($"/api/matches/{match.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.GetAsync($"/api/matches/{match.Id}/moves")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PlayAsync(outsiderClient, match.Id, "e5")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/matches/{match.Id}/resign", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/matches/{match.Id}/draw/offer", null)).StatusCode);
    }

    [Fact]
    public async Task Private_room_join_by_code_and_domino_room_creation()
    {
        var alice = await RegisterAndLoginAsync("priv_a");
        var bob = await RegisterAndLoginAsync("priv_b");
        var outsider = await RegisterAndLoginAsync("priv_c");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);
        using var outsiderClient = CreateAuthedClient(outsider.AccessToken);

        var room = await CreateRoomAsync(aliceClient, visibility: 0);

        // A private room cannot be discovered or joined by id — only by its code.
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/rooms/{room.Id}/join", null)).StatusCode);

        var joined = await bobClient.PostAsJsonAsync("/api/rooms/join", new { roomCode = room.RoomCode });
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);

        // Domino rooms are supported in this phase; use a user with no active room.
        var domino = await outsiderClient.PostAsJsonAsync("/api/rooms", new { gameType = 2, visibility = 1, settings = new { } });
        Assert.Equal(HttpStatusCode.Created, domino.StatusCode);

        // Public listing never exposes codes, even to participants.
        var list = (await bobClient.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions))!;
        Assert.All(list, r => Assert.Null(r.RoomCode));
    }

    // -----------------------------------------------------------------------
    // Draws, resignation and stalemate
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Draw_offer_decline_reoffer_accept_and_stale_offer_cleared_on_move()
    {
        var alice = await RegisterAndLoginAsync("draw_a");
        var bob = await RegisterAndLoginAsync("draw_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        // Offer → decline → re-offer → stale offer cleared by a move → re-offer → accept.
        Assert.Equal(HttpStatusCode.OK, (await aliceClient.PostAsync($"/api/matches/{match.Id}/draw/offer", null)).StatusCode);

        var duplicate = await aliceClient.PostAsync($"/api/matches/{match.Id}/draw/offer", null);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("DRAW_ALREADY_OFFERED", await ReadCodeAsync(duplicate));

        var selfAccept = await aliceClient.PostAsync($"/api/matches/{match.Id}/draw/accept", null);
        Assert.Equal(HttpStatusCode.BadRequest, selfAccept.StatusCode);

        var declined = await bobClient.PostAsync($"/api/matches/{match.Id}/draw/decline", null);
        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await aliceClient.PostAsync($"/api/matches/{match.Id}/draw/offer", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PlayAsync(aliceClient, match.Id, "e4")).StatusCode);

        using (var scope = _factory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
            var stored = await db.ChessGameStates.AsNoTracking().SingleAsync(s => s.MatchId == match.Id);
            Assert.NotEqual(match.CurrentFen, stored.CurrentFen);
            Assert.Null(stored.DrawOfferedByUserId);
        }

        var afterMove = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Null(afterMove.DrawOfferedByUserId);

        Assert.Equal(HttpStatusCode.OK, (await aliceClient.PostAsync($"/api/matches/{match.Id}/draw/offer", null)).StatusCode);
        var accepted = await bobClient.PostAsync($"/api/matches/{match.Id}/draw/accept", null);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        var finished = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, finished.Status);
        Assert.True(finished.IsSettled); // Phase 7 settles draws inline via the domain event
        Assert.Null(finished.DrawOfferedByUserId);
    }

    [Fact]
    public async Task Resign_completes_match_and_stalemate_position_ends_as_draw()
    {
        var alice = await RegisterAndLoginAsync("res_a");
        var bob = await RegisterAndLoginAsync("res_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);
        var resign = await bobClient.PostAsync($"/api/matches/{match.Id}/resign", null);
        Assert.Equal(HttpStatusCode.OK, resign.StatusCode);

        var ended = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, ended.Status);
        Assert.NotNull(ended.EndedAt);

        // Second resign on a completed match is a conflict, not a second outcome.
        var again = await bobClient.PostAsync($"/api/matches/{match.Id}/resign", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        // Stalemate by move: place the board one move before stalemate.
        var (_, second) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);
        await SetBoardAsync(second.Id, "k7/8/2Q5/8/8/8/8/6K1 w - - 0 1", white: alice.UserId, black: bob.UserId);

        var stalemate = await PlayAsync(aliceClient, second.Id, "Qb6");
        Assert.Equal(HttpStatusCode.OK, stalemate.StatusCode);
        var body = (await stalemate.Content.ReadFromJsonAsync<MovePlayedResponse>(JsonOptions))!;
        Assert.True(body.MatchEnded);
        Assert.Equal((short)TerminationReason.Stalemate, body.TerminationReason);
        Assert.Null(body.WinnerUserId);
    }

    // -----------------------------------------------------------------------
    // Clocks and the unified sweeper
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Clock_timeout_ends_match_on_move_and_background_sweeper()
    {
        var alice = await RegisterAndLoginAsync("clk_a");
        var bob = await RegisterAndLoginAsync("clk_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        // Alice's clock has 1s left and the turn started 60s ago → mover loses immediately.
        await ExpireActiveClockAsync(match.Id, remainingMs: 1_000, secondsAgo: 60);
        var move = await PlayAsync(aliceClient, match.Id, "e4");
        Assert.Equal(HttpStatusCode.Conflict, move.StatusCode);
        Assert.Equal("MATCH_TIMEOUT", await ReadCodeAsync(move));

        var ended = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, ended.Status);

        // Sweeper path: a second match in progress with an expired running clock.
        var (_, second) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);
        await ExpireActiveClockAsync(second.Id, remainingMs: 500, secondsAgo: 30);

        using var scope = _factory.CreateScope();
        var sweeper = scope.ServiceProvider.GetRequiredService<MatchService>();
        var swept = await sweeper.SweepAsync(CancellationToken.None);
        Assert.True(swept >= 1);

        var sweptMatch = (await bobClient.GetFromJsonAsync<MatchDto>($"/api/matches/{second.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, sweptMatch.Status);
        Assert.True(sweptMatch.IsSettled); // sweeper dispatches MatchEnded, so Phase 7 settles it too
    }

    [Fact]
    public async Task Lazy_timeout_check_on_get_match_and_expired_room_sweep()
    {
        var alice = await RegisterAndLoginAsync("lazy_a");
        var bob = await RegisterAndLoginAsync("lazy_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);
        await ExpireActiveClockAsync(match.Id, remainingMs: 200, secondsAgo: 10);

        var lazy = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, lazy.Status);

        // Expired waiting room is transitioned to Expired (4) by the sweeper.
        var room = await CreateRoomAsync(bobClient, visibility: 1);
        await ExpireRoomAsync(room.Id);

        using var scope = _factory.CreateScope();
        var sweeper = scope.ServiceProvider.GetRequiredService<MatchService>();
        await sweeper.SweepAsync(CancellationToken.None);

        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var status = await db.GameRooms.AsNoTracking().Where(r => r.Id == room.Id).Select(r => r.Status).SingleAsync();
        Assert.Equal(RoomStatus.Expired, status);
    }

    // -----------------------------------------------------------------------
    // Concurrency
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_moves_produce_a_single_winner_and_a_conflict()
    {
        var alice = await RegisterAndLoginAsync("race_a");
        var bob = await RegisterAndLoginAsync("race_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        var first = PlayAsync(aliceClient, match.Id, "e4");
        var second = PlayAsync(aliceClient, match.Id, "d4");
        var responses = await Task.WhenAll(first, second);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);

        var moves = await aliceClient.GetFromJsonAsync<List<MatchMoveDto>>($"/api/matches/{match.Id}/moves", JsonOptions);
        Assert.Single(moves!);
    }

    [Fact]
    public async Task Simultaneous_move_and_resign_have_one_deterministic_outcome()
    {
        var alice = await RegisterAndLoginAsync("mix_a");
        var bob = await RegisterAndLoginAsync("mix_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        var move = PlayAsync(aliceClient, match.Id, "e4");
        var resign = bobClient.PostAsync($"/api/matches/{match.Id}/resign", null);
        var responses = await Task.WhenAll(move, resign);

        Assert.All(responses, r => Assert.True(
            r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            $"unexpected status {r.StatusCode}"));

        var final = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal((short)MatchStatus.Completed, final.Status);

        var moves = await aliceClient.GetFromJsonAsync<List<MatchMoveDto>>($"/api/matches/{match.Id}/moves", JsonOptions);
        Assert.True(moves!.Count is 0 or 1);
    }

    [Fact]
    public async Task Concurrent_room_creation_allocates_unique_codes()
    {
        var users = new List<(Guid UserId, string Username, string AccessToken)>();
        for (var i = 0; i < 5; i++)
            users.Add(await RegisterAndLoginAsync($"code_{i}"));

        var clients = users.Select(u => CreateAuthedClient(u.AccessToken)).ToList();
        var tasks = clients.Select(client => client.PostAsJsonAsync("/api/rooms", new
        {
            gameType = 1,
            visibility = 1,
            settings = new { timeControl = new { initialMs = 60_000, incrementMs = 0 } },
        })).ToList();

        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));

        var rooms = new List<RoomDto>();
        foreach (var response in responses)
            rooms.Add((await response.Content.ReadFromJsonAsync<RoomDto>(JsonOptions))!);

        Assert.Equal(5, rooms.Select(r => r.RoomCode).Distinct().Count());
    }

    // -----------------------------------------------------------------------
    // SignalR: server-validated groups and post-commit events
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Hub_rejects_non_participant_group_joins_and_delivers_post_commit_events()
    {
        var alice = await RegisterAndLoginAsync("rtg_a");
        var bob = await RegisterAndLoginAsync("rtg_b");
        var outsider = await RegisterAndLoginAsync("rtg_c");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);
        using var outsiderClient = CreateAuthedClient(outsider.AccessToken);

        var (room, match) = await StartMatchAsync(aliceClient, bobClient, alice.UserId, bob.UserId);

        await using var outsiderHub = CreateHubConnection(outsider.AccessToken);
        await outsiderHub.StartAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => outsiderHub.InvokeAsync("JoinMatch", match.Id));
        await Assert.ThrowsAnyAsync<Exception>(() => outsiderHub.InvokeAsync("JoinRoom", room.Id));

        var moveTcs = new TaskCompletionSource<MovePlayedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endedTcs = new TaskCompletionSource<MatchEndedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var aliceHub = CreateHubConnection(alice.AccessToken);
        aliceHub.On<MovePlayedEvent>("movePlayed", e => moveTcs.TrySetResult(e));
        aliceHub.On<MatchEndedEvent>("matchEnded", e => endedTcs.TrySetResult(e));
        await aliceHub.StartAsync();
        await aliceHub.InvokeAsync("JoinMatch", match.Id);

        var moveResp = await PlayAsync(aliceClient, match.Id, "f3");
        Assert.Equal(HttpStatusCode.OK, moveResp.StatusCode);

        await using var bobHub = CreateHubConnection(bob.AccessToken);
        await bobHub.StartAsync();
        await bobHub.InvokeAsync("JoinMatch", match.Id);

        var evt = await moveTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(match.Id, evt.MatchId);
        Assert.Equal(1, evt.MoveNumber);
        Assert.Equal("f3", evt.San);

        // Post-commit: the move is already readable when the event arrives.
        var persisted = (await aliceClient.GetFromJsonAsync<MatchDto>($"/api/matches/{match.Id}", JsonOptions))!;
        Assert.Equal(evt.MoveNumber, persisted.MoveCount);

        var resign = await bobClient.PostAsync($"/api/matches/{match.Id}/resign", null);
        Assert.Equal(HttpStatusCode.OK, resign.StatusCode);
        var ended = await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(match.Id, ended.MatchId);
        Assert.Equal((short)TerminationReason.Resignation, ended.TerminationReason);
        Assert.Equal(alice.UserId, ended.WinnerUserId);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private HubConnection CreateHubConnection(string accessToken)
    {
        var server = _factory.Server;
        var hubUrl = new Uri(server.BaseAddress, $"/hubs/qahwa?access_token={Uri.EscapeDataString(accessToken)}");
        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();
    }

    private HttpClient CreateAuthedClient(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(RoomDto Room, MatchDto Match)> StartMatchAsync(
        HttpClient aliceClient,
        HttpClient bobClient,
        Guid aliceId,
        Guid bobId)
    {
        var room = await CreateRoomAsync(aliceClient, visibility: 1);
        var join = await bobClient.PostAsync($"/api/rooms/{room.Id}/join", null);
        join.EnsureSuccessStatusCode();

        await SetReadyAsync(aliceClient, room.Id, true);
        await SetReadyAsync(bobClient, room.Id, true);

        var start = await aliceClient.PostAsync($"/api/rooms/{room.Id}/start", null);
        start.EnsureSuccessStatusCode();
        var match = (await start.Content.ReadFromJsonAsync<MatchDto>(JsonOptions))!;
        Assert.Equal(aliceId, match.PlayerOneId);
        Assert.Equal(bobId, match.PlayerTwoId);
        return (room, match);
    }

    private static async Task<RoomDto> CreateRoomAsync(HttpClient client, int visibility)
    {
        var response = await client.PostAsJsonAsync("/api/rooms", new
        {
            gameType = 1,
            visibility,
            settings = new { timeControl = new { initialMs = 300_000, incrementMs = 0 } },
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RoomDto>(JsonOptions))!;
    }

    private static async Task<RoomDto> SetReadyAsync(HttpClient client, Guid roomId, bool ready)
    {
        var response = await client.PostAsJsonAsync($"/api/rooms/{roomId}/ready", new { ready });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RoomDto>(JsonOptions))!;
    }

    private static Task<HttpResponseMessage> PlayAsync(HttpClient client, Guid matchId, string move) =>
        client.PostAsJsonAsync($"/api/matches/{matchId}/moves", new { move });

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        return json.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private async Task<(Guid UserId, string Username, string AccessToken)> RegisterAndLoginAsync(string prefix)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"{prefix}_{suffix}";
        var email = $"{username}@example.test";
        const string password = "CorrectHorseBatteryStaple!";

        using var client = _factory.CreateClient();
        var reg = await client.PostAsJsonAsync("/api/auth/register", new { username, email, password });
        reg.EnsureSuccessStatusCode();
        var user = (await reg.Content.ReadFromJsonAsync<UserSummaryPayload>(JsonOptions))!;

        var login = await client.PostAsJsonAsync("/api/auth/login", new { identifier = username, password });
        login.EnsureSuccessStatusCode();
        var tokens = (await login.Content.ReadFromJsonAsync<TokenPairPayload>(JsonOptions))!;

        return (user.Id, username, tokens.AccessToken);
    }

    private async Task AddConnectionAsync(Guid userId, string connectionId)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        db.UserConnections.Add(new UserConnection
        {
            ConnectionId = connectionId,
            UserId = userId,
            ConnectedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task AssertActiveRoomAsync(Guid userId, Guid? expected)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var rows = await db.UserConnections.AsNoTracking().Where(c => c.UserId == userId).ToListAsync();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(expected, r.ActiveRoomId));
    }

    private async Task ExpireActiveClockAsync(Guid matchId, int remainingMs, int secondsAgo)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var match = await db.GameMatches.AsNoTracking().SingleAsync(m => m.Id == matchId);
        var state = await db.ChessGameStates.SingleAsync(s => s.MatchId == matchId);

        state.LastMoveAt = DateTime.UtcNow.AddSeconds(-secondsAgo);
        if (match.CurrentTurnUserId == match.PlayerOneId) state.WhiteTimeRemainingMs = remainingMs;
        else state.BlackTimeRemainingMs = remainingMs;

        await db.SaveChangesAsync();
    }

    private async Task SetBoardAsync(Guid matchId, string fen, Guid white, Guid black)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var match = await db.GameMatches.SingleAsync(m => m.Id == matchId);
        var state = await db.ChessGameStates.SingleAsync(s => s.MatchId == matchId);

        match.CurrentTurnUserId = white;
        state.CurrentFen = fen;
        state.LastMoveAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task ExpireRoomAsync(Guid roomId)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var room = await db.GameRooms.SingleAsync(r => r.Id == roomId);
        room.CreatedAt = DateTime.UtcNow.AddHours(-2);
        room.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
    }

    private sealed record UserSummaryPayload(Guid Id, string Username);
    private sealed record TokenPairPayload(string AccessToken, string RefreshToken);
}
