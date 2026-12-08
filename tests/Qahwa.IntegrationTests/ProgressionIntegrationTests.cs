using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Modules.Gaming;
using Qahwa.Modules.Progression;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Phase 7 acceptance: atomic idempotent settlement, XP ledger + Elo + levels, anti-abuse,
/// the restart sweeper, SignalR post-commit events and the read endpoint surface.
/// Every test runs against its own disposable PostgreSQL 16 container (never the dev volume).
/// </summary>
[Collection("postgres")]
public class ProgressionIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly QahwaApiFactory _factory;

    public ProgressionIntegrationTests(PostgresFixture postgres) =>
        _factory = new QahwaApiFactory(postgres.ConnectionString);

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _factory.Dispose();
    }

    // -----------------------------------------------------------------------
    // WS1: settlement writes the immutable gate row, ledgers and aggregates
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Completed_match_settles_result_ledger_statistics_and_ratings()
    {
        var alice = await RegisterAndLoginAsync("prg_win");
        var bob = await RegisterAndLoginAsync("prg_lose");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient);

        // The anti-abuse window is wall-clock: a test plays its moves in seconds, so age the
        // match to a realistic duration (>= 15s) without touching the clock state.
        await BackdateMatchStartAsync(match.Id, secondsAgo: 60);

        foreach (var (client, move) in new[]
                 {
                     (aliceClient, "e4"), (bobClient, "e5"),
                     (aliceClient, "Qh5"), (bobClient, "Nc6"),
                     (aliceClient, "Bc4"), (bobClient, "Nf6"),
                     (aliceClient, "Qxf7#"),
                 })
        {
            var response = await PlayAsync(client, match.Id, move);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();

        // Gate flag flipped after the commit.
        var stored = await db.GameMatches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        Assert.True(stored.IsSettled);

        // match_results: born with final computed values, immutable afterwards.
        var result = await db.MatchResults.AsNoTracking().SingleAsync(r => r.MatchId == match.Id);
        Assert.Equal(alice.UserId, result.WinnerId);
        Assert.Equal(bob.UserId, result.LoserId);
        Assert.False(result.IsDraw);
        Assert.Equal(TerminationReason.Checkmate, result.TerminationReason);
        Assert.Equal(50, result.P1XpAwarded);
        Assert.Equal(10, result.P2XpAwarded);
        Assert.Equal(1200, result.P1RatingBefore);
        Assert.Equal(1216, result.P1RatingAfter);  // K=32, equal ratings, score 1 -> +16
        Assert.Equal(1200, result.P2RatingBefore);
        Assert.Equal(1184, result.P2RatingAfter);  // exact zero-sum
        Assert.True(result.DurationSeconds >= 0);

        // Exactly two immutable XP ledger rows, correct source types and running totals.
        var ledger = await db.XpTransactions.AsNoTracking()
            .Where(t => t.MatchId == match.Id)
            .ToListAsync();
        Assert.Equal(2, ledger.Count);

        var aliceXp = ledger.Single(t => t.UserId == alice.UserId);
        Assert.Equal(XpSourceType.MatchWin, aliceXp.SourceType);
        Assert.Equal(50, aliceXp.XpDelta);
        Assert.Equal(50, aliceXp.XpAfter);

        var bobXp = ledger.Single(t => t.UserId == bob.UserId);
        Assert.Equal(XpSourceType.MatchLoss, bobXp.SourceType);
        Assert.Equal(10, bobXp.XpDelta);
        Assert.Equal(10, bobXp.XpAfter);

        // Aggregates: W/L/D + games + XP + level, and per-game ratings.
        var aliceStats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == alice.UserId);
        Assert.Equal(1, aliceStats.TotalWins);
        Assert.Equal(0, aliceStats.TotalLosses);
        Assert.Equal(1, aliceStats.TotalGamesPlayed);
        Assert.Equal(50, aliceStats.TotalXp);
        Assert.Equal(1, aliceStats.PlayerLevel);

        var bobStats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == bob.UserId);
        Assert.Equal(1, bobStats.TotalLosses);
        Assert.Equal(10, bobStats.TotalXp);

        var aliceRating = await db.GameRatings.AsNoTracking()
            .SingleAsync(r => r.UserId == alice.UserId && r.GameType == GameType.Chess);
        Assert.Equal(1216, aliceRating.Rating);
        Assert.Equal(1216, aliceRating.PeakRating);
        Assert.Equal(1, aliceRating.Wins);
        Assert.Equal(1, aliceRating.GamesPlayed);

        var bobRating = await db.GameRatings.AsNoTracking()
            .SingleAsync(r => r.UserId == bob.UserId && r.GameType == GameType.Chess);
        Assert.Equal(1184, bobRating.Rating);
        Assert.Equal(1, bobRating.Losses);

        // Zero-sum held across the persisted pair.
        Assert.Equal(2400, aliceRating.Rating + bobRating.Rating);
    }

    // -----------------------------------------------------------------------
    // WS1: anti-abuse (<15s OR <4 moves) -> 0 XP, rating unchanged, W/L counted
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Sub_threshold_match_settles_with_zero_XP_and_unchanged_rating()
    {
        var alice = await RegisterAndLoginAsync("prg_abu_w");
        var bob = await RegisterAndLoginAsync("prg_abu_l");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var (_, match) = await StartMatchAsync(aliceClient, bobClient);

        // Instant resignation: 0 moves and <15 seconds — both thresholds are strict ORs.
        var resign = await bobClient.PostAsync($"/api/matches/{match.Id}/resign", null);
        Assert.Equal(HttpStatusCode.OK, resign.StatusCode);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();

        var result = await db.MatchResults.AsNoTracking().SingleAsync(r => r.MatchId == match.Id);
        Assert.Equal(alice.UserId, result.WinnerId);
        Assert.Equal(0, result.P1XpAwarded);
        Assert.Equal(0, result.P2XpAwarded);
        Assert.Equal(1200, result.P1RatingBefore);
        Assert.Equal(1200, result.P1RatingAfter);
        Assert.Equal(1200, result.P2RatingBefore);
        Assert.Equal(1200, result.P2RatingAfter);

        // Counters still increment — only XP and rating are zeroed.
        var aliceStats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == alice.UserId);
        Assert.Equal(1, aliceStats.TotalWins);
        Assert.Equal(1, aliceStats.TotalGamesPlayed);
        Assert.Equal(0, aliceStats.TotalXp);

        var bobStats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == bob.UserId);
        Assert.Equal(1, bobStats.TotalLosses);
        Assert.Equal(1, bobStats.TotalGamesPlayed);

        var aliceRating = await db.GameRatings.AsNoTracking()
            .SingleAsync(r => r.UserId == alice.UserId && r.GameType == GameType.Chess);
        Assert.Equal(1200, aliceRating.Rating);
        Assert.Equal(1, aliceRating.GamesPlayed); // game counted, rating untouched

        // Ledger rows exist with delta 0 (schema allows it for non-admin source types).
        var ledger = await db.XpTransactions.AsNoTracking()
            .Where(t => t.MatchId == match.Id)
            .ToListAsync();
        Assert.Equal(2, ledger.Count);
        Assert.All(ledger, t => Assert.Equal(0, t.XpDelta));

        // Read contract flags the abuse settlement.
        var outcome = await aliceClient.GetFromJsonAsync<MatchResultDto>(
            $"/api/matches/{match.Id}/result", JsonOptions);
        Assert.NotNull(outcome);
        Assert.True(outcome!.IsAntiAbuse);
        Assert.Equal(0, outcome.P1XpAwarded);
    }

    // -----------------------------------------------------------------------
    // WS1/WS2: idempotent gate — double delivery settles exactly once
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Settlement_is_idempotent_across_repeated_calls()
    {
        var alice = await RegisterAndLoginAsync("prg_id_w");
        var bob = await RegisterAndLoginAsync("prg_id_l");

        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: alice.UserId,
            terminationReason: (short)TerminationReason.Resignation, moveCount: 6, durationSeconds: 60);

        using var scope = _factory.CreateScope();
        var settlement = scope.ServiceProvider.GetRequiredService<ISettlementService>();

        var first = await settlement.SettleMatchAsync(matchId);
        Assert.Equal(SettlementStatus.Settled, first.Status);

        var second = await settlement.SettleMatchAsync(matchId);
        Assert.Equal(SettlementStatus.AlreadySettled, second.Status);

        var third = await settlement.SettleMatchAsync(matchId);
        Assert.Equal(SettlementStatus.AlreadySettled, third.Status);

        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        Assert.Equal(1, await db.MatchResults.CountAsync(r => r.MatchId == matchId));
        Assert.Equal(2, await db.XpTransactions.CountAsync(t => t.MatchId == matchId));

        var stats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == alice.UserId);
        Assert.Equal(1, stats.TotalWins);
        Assert.Equal(50, stats.TotalXp); // exactly one award, never doubled
    }

    [Fact]
    public async Task Concurrent_settlements_race_to_a_single_gate_winner()
    {
        var alice = await RegisterAndLoginAsync("prg_race_w");
        var bob = await RegisterAndLoginAsync("prg_race_l");

        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: bob.UserId,
            terminationReason: (short)TerminationReason.Checkmate, moveCount: 8, durationSeconds: 90);

        // Three scopes = three connections: a shared scope would serialize on one DbContext.
        using var scope1 = _factory.CreateScope();
        using var scope2 = _factory.CreateScope();
        using var scope3 = _factory.CreateScope();

        var results = await Task.WhenAll(
            scope1.ServiceProvider.GetRequiredService<ISettlementService>().SettleMatchAsync(matchId),
            scope2.ServiceProvider.GetRequiredService<ISettlementService>().SettleMatchAsync(matchId),
            scope3.ServiceProvider.GetRequiredService<ISettlementService>().SettleMatchAsync(matchId));

        Assert.Equal(1, results.Count(r => r.Status == SettlementStatus.Settled));
        Assert.Equal(2, results.Count(r => r.Status == SettlementStatus.AlreadySettled));

        var db = scope1.ServiceProvider.GetRequiredService<QahwaDbContext>();
        Assert.Equal(1, await db.MatchResults.CountAsync(r => r.MatchId == matchId));
        Assert.Equal(2, await db.XpTransactions.CountAsync(t => t.MatchId == matchId));

        var winnerStats = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == bob.UserId);
        Assert.Equal(1, winnerStats.TotalWins);
    }

    // -----------------------------------------------------------------------
    // WS2: restart sweeper settles matches whose domain event was lost
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Sweeper_settles_orphaned_finished_match()
    {
        var alice = await RegisterAndLoginAsync("prg_sw_w");
        var bob = await RegisterAndLoginAsync("prg_sw_l");

        // Crash simulation: match committed as finished, event handler never ran
        // (no match_results row, is_settled = false) — only the durable outcome bridge remains.
        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: alice.UserId,
            terminationReason: (short)TerminationReason.Timeout, moveCount: 12, durationSeconds: 300);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        Assert.False(await db.GameMatches.AsNoTracking().AnyAsync(m => m.Id == matchId && m.IsSettled));

        var sweeper = scope.ServiceProvider.GetRequiredService<ProgressionSettlementSweeper>();
        var settled = await sweeper.SweepOnceAsync();
        Assert.True(settled >= 1);

        var stored = await db.GameMatches.AsNoTracking().SingleAsync(m => m.Id == matchId);
        Assert.True(stored.IsSettled);
        Assert.Equal(1, await db.MatchResults.CountAsync(r => r.MatchId == matchId));
        Assert.Equal(2, await db.XpTransactions.CountAsync(t => t.MatchId == matchId));

        // A second pass finds nothing left to do for this match.
        var settlement = scope.ServiceProvider.GetRequiredService<ISettlementService>();
        Assert.Equal(SettlementStatus.AlreadySettled, (await settlement.SettleMatchAsync(matchId)).Status);
    }

    [Fact]
    public async Task Sweeper_returns_zero_when_no_match_is_pending()
    {
        using var scope = _factory.CreateScope();
        var sweeper = scope.ServiceProvider.GetRequiredService<ProgressionSettlementSweeper>();

        var first = await sweeper.SweepOnceAsync();
        var second = await sweeper.SweepOnceAsync(); // idempotent pass, nothing new pending
        Assert.Equal(0, second); // first pass already drained (>= 0); second must be a clean no-op
        Assert.True(first >= 0);
    }

    // -----------------------------------------------------------------------
    // WS3: level-up + SignalR post-commit events
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Settlement_dispatches_matchSettled_and_levelUp_post_commit()
    {
        var alice = await RegisterAndLoginAsync("prg_lvl_w");
        var bob = await RegisterAndLoginAsync("prg_lvl_l");

        // Park the winner just below the Level 2 threshold (100 XP).
        using (var boostScope = _factory.CreateScope())
        {
            var boostDb = boostScope.ServiceProvider.GetRequiredService<QahwaDbContext>();
            var statistics = await boostDb.PlayerStatistics.SingleAsync(s => s.UserId == alice.UserId);
            statistics.TotalXp = 95;
            await boostDb.SaveChangesAsync();
        }

        await using var aliceHub = CreateHubConnection(alice.AccessToken);
        var settledTcs = new TaskCompletionSource<MatchSettledEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var levelUpTcs = new TaskCompletionSource<LevelUpEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        aliceHub.On<MatchSettledEvent>("matchSettled", e => settledTcs.TrySetResult(e));
        aliceHub.On<LevelUpEvent>("levelUp", e => levelUpTcs.TrySetResult(e));
        await aliceHub.StartAsync();

        // SignalR group membership is established by the server's OnConnectedAsync, which can
        // complete just after the client's handshake returns. Probe `user:{id}` membership with
        // a round-trip (retried, since the probe itself can beat the join) so the settlement
        // dispatch fired milliseconds later cannot race the group join — the same implicit
        // barrier the Gaming tests get from their JoinMatch round-trip.
        var readyTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        aliceHub.On<string>("connectionReady", _ => readyTcs.TrySetResult("ok"));
        var hubContext = _factory.Services.GetRequiredService<IHubContext<Qahwa.Api.Infrastructure.Realtime.QahwaHub>>();
        var readyDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!readyTcs.Task.IsCompleted && DateTime.UtcNow < readyDeadline)
        {
            await hubContext.Clients.Group($"user:{alice.UserId:D}").SendAsync("connectionReady", "ok");
            try { await readyTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(200)); }
            catch (TimeoutException) { /* group join not observable yet; retry */ }
        }
        Assert.True(readyTcs.Task.IsCompleted, "user group never became reachable within 5s");

        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: alice.UserId,
            terminationReason: (short)TerminationReason.Checkmate, moveCount: 9, durationSeconds: 120);

        using var scope = _factory.CreateScope();
        var settlement = scope.ServiceProvider.GetRequiredService<ISettlementService>();
        var result = await settlement.SettleMatchAsync(matchId);
        Assert.Equal(SettlementStatus.Settled, result.Status);

        var settled = await settledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(matchId, settled.MatchId);
        Assert.Equal(alice.UserId, settled.WinnerUserId);
        Assert.Equal(bob.UserId, settled.LoserUserId);
        Assert.False(settled.IsDraw);
        Assert.False(settled.IsAntiAbuse);
        Assert.Equal(1200, settled.P1RatingBefore);
        Assert.Equal(1216, settled.P1RatingAfter);
        Assert.Equal(50, settled.P1XpAwarded);

        var levelUp = await levelUpTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(alice.UserId, levelUp.UserId);
        Assert.Equal(1, levelUp.OldLevel);
        Assert.Equal(2, levelUp.NewLevel);
        Assert.Equal("Visitor", levelUp.Title);

        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var statistics2 = await db.PlayerStatistics.AsNoTracking().SingleAsync(s => s.UserId == alice.UserId);
        Assert.Equal(2, statistics2.PlayerLevel);
        Assert.Equal(145, statistics2.TotalXp); // 95 parked + 50 awarded

        // Post-commit ordering: the ledger was already durable when the event arrived.
        var ledger = await db.XpTransactions.AsNoTracking()
            .SingleAsync(t => t.MatchId == matchId && t.UserId == alice.UserId);
        Assert.Equal(145, ledger.XpAfter);
    }

    // -----------------------------------------------------------------------
    // WS3: read endpoints
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Me_levels_leaderboard_and_transactions_serve_the_read_model()
    {
        var alice = await RegisterAndLoginAsync("prg_me_w");
        var bob = await RegisterAndLoginAsync("prg_me_l");
        var outsider = await RegisterAndLoginAsync("prg_me_o");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);

        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: alice.UserId,
            terminationReason: (short)TerminationReason.Resignation, moveCount: 7, durationSeconds: 240);

        using (var scope = _factory.CreateScope())
        {
            var settlement = scope.ServiceProvider.GetRequiredService<ISettlementService>();
            Assert.Equal(SettlementStatus.Settled, (await settlement.SettleMatchAsync(matchId)).Status);
        }

        // GET /api/progression/me
        var me = (await aliceClient.GetFromJsonAsync<ProgressionMeDto>(
            "/api/progression/me", JsonOptions))!;
        Assert.Equal(alice.UserId, me.UserId);
        Assert.Equal(1, me.PlayerLevel);
        Assert.Equal("Newcomer", me.Title);
        Assert.Equal(50, me.TotalXp);
        Assert.Equal(50, me.XpIntoCurrentLevel);
        Assert.Equal(100, me.XpRequiredForNextLevel);
        Assert.Equal(50, me.XpRemainingToNextLevel);
        Assert.False(me.IsMaxLevel);
        Assert.Equal(1, me.TotalWins);
        Assert.Equal(0, me.TotalLosses);
        Assert.Equal(1, me.TotalGamesPlayed);
        Assert.Equal(2, me.Ratings.Count);

        var chess = me.Ratings.Single(r => r.GameType == GameType.Chess);
        Assert.Equal(1216, chess.Rating);
        Assert.Equal(1216, chess.PeakRating);
        Assert.Equal(1, chess.Wins);
        Assert.Equal(0, chess.Draws);
        var domino = me.Ratings.Single(r => r.GameType == GameType.Domino);
        Assert.Equal(1200, domino.Rating);
        Assert.Equal(0, domino.GamesPlayed);

        // GET /api/progression/levels — full seeded curve.
        var levels = (await aliceClient.GetFromJsonAsync<List<LevelDto>>(
            "/api/progression/levels", JsonOptions))!;
        Assert.Equal(20, levels.Count);
        Assert.Equal(new LevelDto(1, 0, "Newcomer"), levels[0]);
        Assert.Equal(new LevelDto(2, 100, "Visitor"), levels[1]);
        Assert.Equal(new LevelDto(20, 23500, "Sultan of Qahwa"), levels[^1]);
        for (var i = 1; i < levels.Count; i++)
            Assert.True(levels[i].RequiredTotalXp > levels[i - 1].RequiredTotalXp);

        // GET /api/progression/leaderboard?gameType=1 — ordered by rating, entry carries identity.
        var leaderboard = (await aliceClient.GetFromJsonAsync<List<LeaderboardEntryDto>>(
            "/api/progression/leaderboard?gameType=1&limit=50", JsonOptions))!;
        Assert.NotEmpty(leaderboard);
        var aliceEntry = leaderboard.Single(e => e.UserId == alice.UserId);
        Assert.Equal(1216, aliceEntry.Rating);
        Assert.Equal("prg", aliceEntry.Username[..3]);
        for (var i = 1; i < leaderboard.Count; i++)
            Assert.True(leaderboard[i - 1].Rating >= leaderboard[i].Rating);
        Assert.Contains(leaderboard, e => e.UserId == outsider.UserId && e.Rating == 1200);

        // GET /api/progression/me/transactions — immutable XP ledger.
        var transactions = (await aliceClient.GetFromJsonAsync<List<XpTransactionDto>>(
            "/api/progression/me/transactions", JsonOptions))!;
        var award = Assert.Single(transactions);
        Assert.Equal(matchId, award.MatchId);
        Assert.Equal(XpSourceType.MatchWin, award.SourceType);
        Assert.Equal(50, award.XpDelta);
        Assert.Equal(50, award.XpAfter);

        // Fresh user with no match history gets an empty ledger, not an error.
        using var outsiderClient = CreateAuthedClient(outsider.AccessToken);
        var empty = await outsiderClient.GetFromJsonAsync<List<XpTransactionDto>>(
            "/api/progression/me/transactions", JsonOptions);
        Assert.NotNull(empty);
        Assert.Empty(empty!);
    }

    [Fact]
    public async Task User_stats_endpoint_serves_public_profile_and_masks_blocked_or_unknown_users()
    {
        var alice = await RegisterAndLoginAsync("prg_usr_a");
        var bob = await RegisterAndLoginAsync("prg_usr_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        // Registration already creates level-1 statistics and both ratings.
        var profile = (await aliceClient.GetFromJsonAsync<ProgressionUserDto>(
            $"/api/progression/users/{bob.Username}", JsonOptions))!;
        Assert.Equal(bob.UserId, profile.UserId);
        Assert.Equal(bob.Username, profile.Username);
        Assert.Equal(1, profile.PlayerLevel);
        Assert.Equal("Newcomer", profile.Title);
        Assert.Equal(0, profile.TotalXp);
        Assert.Equal(0, profile.TotalGamesPlayed);
        Assert.Equal(2, profile.Ratings.Count);
        Assert.All(profile.Ratings, r => Assert.Equal(1200, r.Rating));

        // Username lookup is case-insensitive, like login.
        var upper = await aliceClient.GetAsync($"/api/progression/users/{bob.Username.ToUpperInvariant()}");
        Assert.Equal(HttpStatusCode.OK, upper.StatusCode);

        // Unknown username and hidden user share the same code — no existence oracle.
        var unknown = await aliceClient.GetAsync("/api/progression/users/prg_does_not_exist");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("USER_NOT_FOUND", await ReadCodeAsync(unknown));

        // A block hides the profile in both directions.
        var block = await aliceClient.PostAsJsonAsync("/api/social/blocks", new { username = bob.Username });
        Assert.True(block.IsSuccessStatusCode, $"block failed: {(int)block.StatusCode} {await block.Content.ReadAsStringAsync()}");

        var hiddenByBlocker = await aliceClient.GetAsync($"/api/progression/users/{bob.Username}");
        Assert.Equal(HttpStatusCode.NotFound, hiddenByBlocker.StatusCode);
        Assert.Equal("USER_NOT_FOUND", await ReadCodeAsync(hiddenByBlocker));

        var hiddenForTarget = await bobClient.GetAsync($"/api/progression/users/{alice.Username}");
        Assert.Equal(HttpStatusCode.NotFound, hiddenForTarget.StatusCode);
        Assert.Equal("USER_NOT_FOUND", await ReadCodeAsync(hiddenForTarget));
    }

    [Fact]
    public async Task Match_result_endpoint_enforces_participant_and_settlement_contract()
    {
        var alice = await RegisterAndLoginAsync("prg_res_w");
        var bob = await RegisterAndLoginAsync("prg_res_l");
        var outsider = await RegisterAndLoginAsync("prg_res_o");

        // Stalemate is a draw: winner null on the bridge (invariant #8 shapes the gate row).
        var matchId = await CreateOrphanMatchAsync(
            alice.UserId, bob.UserId, winner: null,
            terminationReason: (short)TerminationReason.Stalemate, moveCount: 40, durationSeconds: 900);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var match = await db.GameMatches.AsNoTracking().SingleAsync(m => m.Id == matchId);

        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var outsiderClient = CreateAuthedClient(outsider.AccessToken);

        // Non-participant → 404 (identifiers are not enumerable).
        var probe = await outsiderClient.GetAsync($"/api/matches/{matchId}/result");
        Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        Assert.Equal("MATCH_NOT_FOUND", await ReadCodeAsync(probe));

        // Participant before settlement → 409 MATCH_NOT_SETTLED.
        var pending = await aliceClient.GetAsync($"/api/matches/{matchId}/result");
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        Assert.Equal("MATCH_NOT_SETTLED", await ReadCodeAsync(pending));

        using (var settleScope = _factory.CreateScope())
        {
            var settlement = settleScope.ServiceProvider.GetRequiredService<ISettlementService>();
            Assert.Equal(SettlementStatus.Settled, (await settlement.SettleMatchAsync(matchId)).Status);
        }

        // After settlement the participant sees the computed facts.
        var settled = (await aliceClient.GetFromJsonAsync<MatchResultDto>(
            $"/api/matches/{matchId}/result", JsonOptions))!;
        Assert.Equal(matchId, settled.MatchId);
        Assert.Null(settled.WinnerUserId);
        Assert.Null(settled.LoserUserId);
        Assert.True(settled.IsDraw);
        Assert.Equal((short)TerminationReason.Stalemate, settled.TerminationReason);
        Assert.Equal(20, settled.P1XpAwarded);
        Assert.Equal(20, settled.P2XpAwarded);
        Assert.Equal(1200, settled.P1RatingBefore);
        Assert.Equal(1200, settled.P1RatingAfter); // equal ratings + draw -> no change
        Assert.Equal(900, settled.DurationSeconds);
        Assert.Equal(40, settled.MoveCount);
        Assert.False(settled.IsAntiAbuse);
        Assert.True(settled.RecordedAt != default);

        // Unknown match → 404 for everyone.
        var missing = await aliceClient.GetAsync($"/api/matches/{Guid.CreateVersion7()}/result");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Commits a finished match exactly as a crashed match-end would leave it: status = 2,
    /// is_settled = false, no gate row — with the durable outcome bridge written into
    /// <c>game_rooms.settings.outcome</c> (the Phase 6/7 contract, spec §5.8).
    /// </summary>
    private async Task<Guid> CreateOrphanMatchAsync(
        Guid playerOne,
        Guid playerTwo,
        Guid? winner,
        short terminationReason,
        int moveCount,
        int durationSeconds)
    {
        var roomId = Guid.CreateVersion7();
        var matchId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        var startedAt = now.AddSeconds(-durationSeconds);
        // Random (v4) code: a v7 prefix is timestamp-derived and collides across calls.
        var roomCode = Guid.NewGuid().ToString("N")[..8];

        var settings = JsonSerializer.Serialize(new
        {
            timeControl = new { initialMs = 300_000, incrementMs = 0 },
            outcome = new { winnerUserId = winner, terminationReason, endedAt = now },
        }, JsonOptions);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO qahwa.game_rooms
                (id, room_code, game_type, visibility, status, host_user_id, max_players, settings, expires_at, created_at)
            VALUES
                ({roomId}, {roomCode}, 1, 1, 0, {playerOne}, 2, {settings}::jsonb,
                 {now.AddHours(1)}, {startedAt})
            """);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO qahwa.game_matches
                (id, room_id, game_type, player_one_id, player_two_id, status, move_count, is_settled, started_at, ended_at)
            VALUES
                ({matchId}, {roomId}, 1, {playerOne}, {playerTwo}, 2, {moveCount}, FALSE,
                 {startedAt}, {now})
            """);

        return matchId;
    }

    /// <summary>
    /// Ages a match's started_at so test games (played in seconds) clear the anti-abuse
    /// duration threshold. Only the match row's timestamps move — clocks are untouched.
    /// </summary>
    private async Task BackdateMatchStartAsync(Guid matchId, int secondsAgo)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var match = await db.GameMatches.SingleAsync(m => m.Id == matchId);
        match.StartedAt = DateTime.UtcNow.AddSeconds(-secondsAgo);
        await db.SaveChangesAsync();
    }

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

    private async Task<(RoomDto Room, MatchDto Match)> StartMatchAsync(HttpClient aliceClient, HttpClient bobClient)
    {
        var create = await aliceClient.PostAsJsonAsync("/api/rooms", new
        {
            gameType = 1,
            visibility = 1,
            settings = new { timeControl = new { initialMs = 300_000, incrementMs = 0 } },
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var room = (await create.Content.ReadFromJsonAsync<RoomDto>(JsonOptions))!;

        var join = await bobClient.PostAsync($"/api/rooms/{room.Id}/join", null);
        join.EnsureSuccessStatusCode();

        foreach (var client in new[] { aliceClient, bobClient })
        {
            var ready = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/ready", new { ready = true });
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        var start = await aliceClient.PostAsync($"/api/rooms/{room.Id}/start", null);
        start.EnsureSuccessStatusCode();
        var match = (await start.Content.ReadFromJsonAsync<MatchDto>(JsonOptions))!;
        return (room, match);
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

    private sealed record UserSummaryPayload(Guid Id, string Username);
    private sealed record TokenPairPayload(string AccessToken, string RefreshToken);
}
