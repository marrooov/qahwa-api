using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Modules.Gaming;
using Xunit;

namespace Qahwa.IntegrationTests;

[Collection("postgres")]
public sealed class MatchmakingIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly QahwaApiFactory _factory;

    public MatchmakingIntegrationTests(PostgresFixture postgres) =>
        _factory = new QahwaApiFactory(postgres.ConnectionString);

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Join_Leave_Status_QueueLifecycle_Works()
    {
        var p1 = await RegisterAndLoginAsync("mm_q1");
        using var p1Client = CreateAuthedClient(p1.AccessToken);

        // 1. Initial status: idle
        var initialStatus = await p1Client.GetFromJsonAsync<MatchmakingStatusResponse>("/api/matchmaking/status", JsonOptions);
        Assert.NotNull(initialStatus);
        Assert.False(initialStatus!.InQueue);
        Assert.False(initialStatus.Matched);

        // 2. Join queue (Domino = 2) -> 202 Accepted
        var joinRes = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 });
        Assert.Equal(HttpStatusCode.Accepted, joinRes.StatusCode);
        var queued = await joinRes.Content.ReadFromJsonAsync<MatchmakingStatusResponse>(JsonOptions);
        Assert.NotNull(queued);
        Assert.True(queued!.InQueue);
        Assert.False(queued.Matched);
        Assert.Equal((short)2, queued.GameType);
        Assert.Equal(1, queued.QueuePosition);

        // 3. Idempotent re-join same gameType -> 202 Accepted
        var rejoinRes = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 });
        Assert.Equal(HttpStatusCode.Accepted, rejoinRes.StatusCode);

        // 4. Join different gameType while queued -> 409 Conflict
        var switchRes = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.Conflict, switchRes.StatusCode);

        // 5. Status shows InQueue = true
        var statusInQueue = await p1Client.GetFromJsonAsync<MatchmakingStatusResponse>("/api/matchmaking/status", JsonOptions);
        Assert.True(statusInQueue!.InQueue);

        // 6. Leave queue -> 204 No Content (and idempotent second leave -> 204)
        var leaveRes = await p1Client.DeleteAsync("/api/matchmaking/leave");
        Assert.Equal(HttpStatusCode.NoContent, leaveRes.StatusCode);
        var leaveAgainRes = await p1Client.DeleteAsync("/api/matchmaking/leave");
        Assert.Equal(HttpStatusCode.NoContent, leaveAgainRes.StatusCode);

        var statusAfterLeave = await p1Client.GetFromJsonAsync<MatchmakingStatusResponse>("/api/matchmaking/status", JsonOptions);
        Assert.False(statusAfterLeave!.InQueue);
    }

    [Fact]
    public async Task FifoPairing_RespectsOrder_SkipsBlockedUsers_AndCreatesMatch()
    {
        var p1 = await RegisterAndLoginAsync("mm_f1");
        var p2 = await RegisterAndLoginAsync("mm_f2");
        var p3 = await RegisterAndLoginAsync("mm_f3");
        using var p1Client = CreateAuthedClient(p1.AccessToken);
        using var p2Client = CreateAuthedClient(p2.AccessToken);
        using var p3Client = CreateAuthedClient(p3.AccessToken);

        // p1 blocks p3 so p1 and p3 must never be paired
        var blockRes = await p1Client.PostAsJsonAsync("/api/social/blocks", new { username = p3.Username });
        Assert.True(blockRes.IsSuccessStatusCode);

        // p1 joins Chess (1) first
        var r1 = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);

        // p3 joins Chess (1) -> blocked by p1, so must NOT pair with p1 (202 Accepted)
        var r3 = await p3Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.Accepted, r3.StatusCode);

        // p2 joins Chess (1) -> pairs FIFO with p1 (oldest unblocked waiter) -> 200 OK
        var r2 = await p2Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var matched = await r2.Content.ReadFromJsonAsync<MatchmakingStatusResponse>(JsonOptions);
        Assert.NotNull(matched);
        Assert.False(matched!.InQueue);
        Assert.True(matched.Matched);
        Assert.NotNull(matched.RoomId);
        Assert.NotNull(matched.MatchId);

        // p1's status now reports Matched = true with the same MatchId
        var p1Status = await p1Client.GetFromJsonAsync<MatchmakingStatusResponse>("/api/matchmaking/status", JsonOptions);
        Assert.True(p1Status!.Matched);
        Assert.Equal(matched.MatchId, p1Status.MatchId);

        // p3 is still waiting in queue
        var p3Status = await p3Client.GetFromJsonAsync<MatchmakingStatusResponse>("/api/matchmaking/status", JsonOptions);
        Assert.True(p3Status!.InQueue);
        Assert.False(p3Status.Matched);

        // Leave the queue so later tests start from a clean matchmaking state.
        Assert.Equal(HttpStatusCode.NoContent, (await p3Client.DeleteAsync("/api/matchmaking/leave")).StatusCode);
    }

    [Fact]
    public async Task ConcurrentJoins_NeverDoublePairSameOpponent()
    {
        var waiter = await RegisterAndLoginAsync("mm_c1");
        var contenderA = await RegisterAndLoginAsync("mm_c2");
        var contenderB = await RegisterAndLoginAsync("mm_c3");
        using var waiterClient = CreateAuthedClient(waiter.AccessToken);
        using var clientA = CreateAuthedClient(contenderA.AccessToken);
        using var clientB = CreateAuthedClient(contenderB.AccessToken);

        // Waiter enters Domino queue first
        var waitRes = await waiterClient.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 });
        Assert.Equal(HttpStatusCode.Accepted, waitRes.StatusCode);

        // Two contenders join simultaneously
        var results = await Task.WhenAll(
            clientA.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 }),
            clientB.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 }));

        // Exactly one gets 200 OK (matched with waiter) and one gets 202 Accepted (queued)
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Accepted);

        // Leave the queue so later tests start from a clean matchmaking state.
        Assert.Equal(HttpStatusCode.NoContent, (await clientA.DeleteAsync("/api/matchmaking/leave")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await clientB.DeleteAsync("/api/matchmaking/leave")).StatusCode);
    }

    [Fact]
    public async Task Join_WhileAlreadyInRoomOrMatch_Returns409Conflict()
    {
        var p1 = await RegisterAndLoginAsync("mm_r1");
        using var p1Client = CreateAuthedClient(p1.AccessToken);

        var roomRes = await p1Client.PostAsJsonAsync("/api/rooms", new
        {
            gameType = 1,
            visibility = 0,
            settings = new { timeControl = new { initialMs = 300_000, incrementMs = 0 } },
        });
        Assert.Equal(HttpStatusCode.Created, roomRes.StatusCode);

        var mmRes = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 1 });
        Assert.Equal(HttpStatusCode.Conflict, mmRes.StatusCode);
    }

    [Fact]
    public async Task MatchFound_SignalREvent_DeliveredPostCommit()
    {
        var p1 = await RegisterAndLoginAsync("mm_s1");
        var p2 = await RegisterAndLoginAsync("mm_s2");
        using var p1Client = CreateAuthedClient(p1.AccessToken);
        using var p2Client = CreateAuthedClient(p2.AccessToken);

        var matchFoundTcs = new TaskCompletionSource<MatchFoundEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var hub = CreateHubConnection(p1.AccessToken);
        hub.On<MatchFoundEvent>("matchFound", evt => matchFoundTcs.TrySetResult(evt));
        await hub.StartAsync();

        var r1 = await p1Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 });
        Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);

        var r2 = await p2Client.PostAsJsonAsync("/api/matchmaking/join", new { gameType = 2 });
        Assert.True(r2.StatusCode == HttpStatusCode.OK,
            $"Expected OK, got {(int)r2.StatusCode}: {await r2.Content.ReadAsStringAsync()}");
        var body = await r2.Content.ReadFromJsonAsync<MatchmakingStatusResponse>(JsonOptions);

        var received = await matchFoundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(body!.MatchId, received.MatchId);
        Assert.Equal(body.RoomId, received.RoomId);
        Assert.Equal(p2.UserId, received.OpponentUserId);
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