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
using Qahwa.Modules.Messaging;
using Xunit;

namespace Qahwa.IntegrationTests;

[Collection("postgres")]
public class MessagingIntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly QahwaApiFactory _factory;

    public MessagingIntegrationTests(PostgresFixture postgres)
    {
        _factory = new QahwaApiFactory(postgres.ConnectionString);
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Create_or_get_conversation_handles_parallel_race_and_non_friends_and_group_501()
    {
        var (aliceId, aliceUsername, aliceToken) = await RegisterAndLoginAsync("msg_a");
        var (bobId, bobUsername, bobToken) = await RegisterAndLoginAsync("msg_b");
        var (_, carolUsername, _) = await RegisterAndLoginAsync("msg_c");

        using var aliceClient = CreateAuthedClient(aliceToken);
        using var bobClient = CreateAuthedClient(bobToken);

        // Non-friends cannot start a direct conversation.
        var nonFriendResp = await aliceClient.PostAsJsonAsync("/api/conversations", new { username = carolUsername });
        Assert.Equal(HttpStatusCode.Forbidden, nonFriendResp.StatusCode);

        // Group conversations are 501 Not Implemented.
        var groupResp = await aliceClient.PostAsJsonAsync("/api/conversations/group", new { });
        Assert.Equal(HttpStatusCode.NotImplemented, groupResp.StatusCode);

        await AddFriendshipAsync(aliceId, bobId);

        // Parallel create-or-get race must yield a single conversation row.
        var task1 = aliceClient.PostAsJsonAsync("/api/conversations", new { username = bobUsername });
        var task2 = bobClient.PostAsJsonAsync("/api/conversations", new { username = aliceUsername });
        var responses = await Task.WhenAll(task1, task2);

        Assert.All(responses, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK));

        var detail1 = await responses[0].Content.ReadFromJsonAsync<ConversationDetailDto>(JsonOptions);
        var detail2 = await responses[1].Content.ReadFromJsonAsync<ConversationDetailDto>(JsonOptions);
        Assert.NotNull(detail1);
        Assert.NotNull(detail2);
        Assert.Equal(detail1!.Id, detail2!.Id);
        Assert.Equal(2, detail1.Participants.Count);
    }

    [Fact]
    public async Task Blocked_pair_cannot_create_conversation_or_send_messages()
    {
        var (aliceId, _, aliceToken) = await RegisterAndLoginAsync("blk_a");
        var (bobId, bobUsername, bobToken) = await RegisterAndLoginAsync("blk_b");
        var (carolId, carolUsername, _) = await RegisterAndLoginAsync("blk_c");

        await AddFriendshipAsync(aliceId, bobId);
        await AddFriendshipAsync(aliceId, carolId);
        await AddBlockAsync(carolId, aliceId);

        using var aliceClient = CreateAuthedClient(aliceToken);
        using var bobClient = CreateAuthedClient(bobToken);

        // Blocked before conversation exists -> 403.
        var blockedCreate = await aliceClient.PostAsJsonAsync("/api/conversations", new { username = carolUsername });
        Assert.Equal(HttpStatusCode.Forbidden, blockedCreate.StatusCode);

        // Create conversation with Bob, then Bob blocks Alice -> sending fails with 409.
        var createResp = await aliceClient.PostAsJsonAsync("/api/conversations", new { username = bobUsername });
        createResp.EnsureSuccessStatusCode();
        var conv = (await createResp.Content.ReadFromJsonAsync<ConversationDetailDto>(JsonOptions))!;

        await AddBlockAsync(bobId, aliceId);

        var sendResp = await aliceClient.PostAsJsonAsync(
            $"/api/conversations/{conv.Id}/messages",
            new { idempotencyKey = Guid.NewGuid(), content = "hi", messageType = 0 });
        Assert.Equal(HttpStatusCode.Conflict, sendResp.StatusCode);

        var bobSendResp = await bobClient.PostAsJsonAsync(
            $"/api/conversations/{conv.Id}/messages",
            new { idempotencyKey = Guid.NewGuid(), content = "hi back", messageType = 0 });
        Assert.Equal(HttpStatusCode.Conflict, bobSendResp.StatusCode);
    }

    [Fact]
    public async Task Send_message_idempotency_replay_unread_counts_and_read_receipts_work()
    {
        var (aliceId, _, aliceToken) = await RegisterAndLoginAsync("snd_a");
        var (bobId, bobUsername, bobToken) = await RegisterAndLoginAsync("snd_b");
        var (carolId, carolUsername, _) = await RegisterAndLoginAsync("snd_c");
        await AddFriendshipAsync(aliceId, bobId);
        await AddFriendshipAsync(aliceId, carolId);

        using var aliceClient = CreateAuthedClient(aliceToken);
        using var bobClient = CreateAuthedClient(bobToken);

        var convAb = await CreateConversationAsync(aliceClient, bobUsername);
        var convAc = await CreateConversationAsync(aliceClient, carolUsername);

        var idemKey = Guid.NewGuid();
        var send1 = await aliceClient.PostAsJsonAsync(
            $"/api/conversations/{convAb.Id}/messages",
            new { idempotencyKey = idemKey, content = "Hello Bob", messageType = 0 });
        Assert.Equal(HttpStatusCode.Created, send1.StatusCode);
        var msg1 = (await send1.Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!;

        // Replay in same conversation -> 200 OK, same ID, no double unread_count increment.
        var replay = await aliceClient.PostAsJsonAsync(
            $"/api/conversations/{convAb.Id}/messages",
            new { idempotencyKey = idemKey, content = "Hello Bob", messageType = 0 });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var msgReplay = (await replay.Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!;
        Assert.Equal(msg1.Id, msgReplay.Id);

        // Reuse same idempotencyKey in another conversation -> 409 Conflict.
        var crossConv = await aliceClient.PostAsJsonAsync(
            $"/api/conversations/{convAc.Id}/messages",
            new { idempotencyKey = idemKey, content = "Cross", messageType = 0 });
        Assert.Equal(HttpStatusCode.Conflict, crossConv.StatusCode);

        // Concurrent send race with a fresh key -> single stored message, unreadCount increments by 1 only.
        var raceKey = Guid.NewGuid();
        var race1 = aliceClient.PostAsJsonAsync(
            $"/api/conversations/{convAb.Id}/messages",
            new { idempotencyKey = raceKey, content = "Race msg", messageType = 0 });
        var race2 = aliceClient.PostAsJsonAsync(
            $"/api/conversations/{convAb.Id}/messages",
            new { idempotencyKey = raceKey, content = "Race msg", messageType = 0 });
        var raceResponses = await Task.WhenAll(race1, race2);
        Assert.All(raceResponses, r => Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK));
        var rMsg1 = (await raceResponses[0].Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!;
        var rMsg2 = (await raceResponses[1].Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!;
        Assert.Equal(rMsg1.Id, rMsg2.Id);

        // Bob has unreadCount == 2; Alice has unreadCount == 0.
        var bobInbox = (await bobClient.GetFromJsonAsync<List<ConversationInboxItemDto>>("/api/conversations", JsonOptions))!;
        var aliceInbox = (await aliceClient.GetFromJsonAsync<List<ConversationInboxItemDto>>("/api/conversations", JsonOptions))!;
        Assert.Equal(2, bobInbox.Single(c => c.Id == convAb.Id).UnreadCount);
        Assert.Equal(0, aliceInbox.Single(c => c.Id == convAb.Id).UnreadCount);

        // Bob marks read up to rMsg1.Id -> resets only Bob's unreadCount; older read cursor does not move backward.
        var readResp = await bobClient.PostAsJsonAsync($"/api/conversations/{convAb.Id}/read", new { lastReadMessageId = rMsg1.Id });
        readResp.EnsureSuccessStatusCode();
        var readReceipt = (await readResp.Content.ReadFromJsonAsync<ReadReceiptResponse>(JsonOptions))!;
        Assert.Equal(rMsg1.Id, readReceipt.LastReadMessageId);
        Assert.Equal(0, readReceipt.UnreadCount);

        var olderReadResp = await bobClient.PostAsJsonAsync($"/api/conversations/{convAb.Id}/read", new { lastReadMessageId = msg1.Id });
        olderReadResp.EnsureSuccessStatusCode();
        var olderReceipt = (await olderReadResp.Content.ReadFromJsonAsync<ReadReceiptResponse>(JsonOptions))!;
        Assert.Equal(rMsg1.Id, olderReceipt.LastReadMessageId);

        // Invalid messageId for conversation -> 400 Bad Request.
        var badRead = await bobClient.PostAsJsonAsync($"/api/conversations/{convAb.Id}/read", new { lastReadMessageId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, badRead.StatusCode);
    }

    [Fact]
    public async Task Keyset_pagination_soft_delete_hide_inbox_masking_and_non_participant_404_work()
    {
        var (aliceId, _, aliceToken) = await RegisterAndLoginAsync("vis_a");
        var (bobId, bobUsername, bobToken) = await RegisterAndLoginAsync("vis_b");
        var (_, _, outsiderToken) = await RegisterAndLoginAsync("vis_c");
        await AddFriendshipAsync(aliceId, bobId);

        using var aliceClient = CreateAuthedClient(aliceToken);
        using var bobClient = CreateAuthedClient(bobToken);
        using var outsiderClient = CreateAuthedClient(outsiderToken);

        var conv = await CreateConversationAsync(aliceClient, bobUsername);

        var sent = new List<MessageDto>();
        for (var i = 1; i <= 4; i++)
        {
            var resp = await aliceClient.PostAsJsonAsync(
                $"/api/conversations/{conv.Id}/messages",
                new { idempotencyKey = Guid.NewGuid(), content = $"m{i}", messageType = 0 });
            resp.EnsureSuccessStatusCode();
            sent.Add((await resp.Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!);
        }

        // Non-participant gets 404 on all conversation/message routes (prevents ID enumeration).
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.GetAsync($"/api/conversations/{conv.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.GetAsync($"/api/conversations/{conv.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsJsonAsync($"/api/conversations/{conv.Id}/messages", new { idempotencyKey = Guid.NewGuid(), content = "x", messageType = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sent[0].Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsync($"/api/conversations/{conv.Id}/messages/{sent[0].Id}/hide", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sent[0].Id}/hide")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsiderClient.PostAsJsonAsync($"/api/conversations/{conv.Id}/read", new { lastReadMessageId = sent[0].Id })).StatusCode);

        // Keyset pagination: limit=2 returns m4, m3; then before=m3 returns m2, m1.
        var page1 = (await bobClient.GetFromJsonAsync<List<MessageDto>>($"/api/conversations/{conv.Id}/messages?limit=2", JsonOptions))!;
        Assert.Equal(new[] { "m4", "m3" }, page1.Select(m => m.Content).ToArray());

        var page2 = (await bobClient.GetFromJsonAsync<List<MessageDto>>($"/api/conversations/{conv.Id}/messages?before={page1[^1].Id}&limit=2", JsonOptions))!;
        Assert.Equal(new[] { "m2", "m1" }, page2.Select(m => m.Content).ToArray());

        // Peer (Bob) cannot delete Alice's message for everyone -> 403 Forbidden.
        var peerDelete = await bobClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sent[3].Id}");
        Assert.Equal(HttpStatusCode.Forbidden, peerDelete.StatusCode);

        // Bob hides m4 (last message) for himself -> masked in Bob's inbox & excluded from Bob's list, still visible to Alice.
        var hideResp = await bobClient.PostAsync($"/api/conversations/{conv.Id}/messages/{sent[3].Id}/hide", null);
        Assert.Equal(HttpStatusCode.NoContent, hideResp.StatusCode);

        var bobInboxHidden = (await bobClient.GetFromJsonAsync<List<ConversationInboxItemDto>>("/api/conversations", JsonOptions))!;
        Assert.Null(bobInboxHidden.Single(c => c.Id == conv.Id).LastMessagePreview);

        var aliceInboxVisible = (await aliceClient.GetFromJsonAsync<List<ConversationInboxItemDto>>("/api/conversations", JsonOptions))!;
        Assert.Equal("m4", aliceInboxVisible.Single(c => c.Id == conv.Id).LastMessagePreview);

        var bobMsgsAfterHide = (await bobClient.GetFromJsonAsync<List<MessageDto>>($"/api/conversations/{conv.Id}/messages", JsonOptions))!;
        Assert.DoesNotContain(bobMsgsAfterHide, m => m.Id == sent[3].Id);

        // Unhide restores m4 for Bob.
        var unhideResp = await bobClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sent[3].Id}/hide");
        Assert.Equal(HttpStatusCode.NoContent, unhideResp.StatusCode);
        var bobMsgsAfterUnhide = (await bobClient.GetFromJsonAsync<List<MessageDto>>($"/api/conversations/{conv.Id}/messages", JsonOptions))!;
        Assert.Contains(bobMsgsAfterUnhide, m => m.Id == sent[3].Id);

        // Alice soft-deletes m4 for everyone -> masked in both inboxes and excluded for both users.
        var delResp = await aliceClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sent[3].Id}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        var aliceInboxAfterDel = (await aliceClient.GetFromJsonAsync<List<ConversationInboxItemDto>>("/api/conversations", JsonOptions))!;
        Assert.Null(aliceInboxAfterDel.Single(c => c.Id == conv.Id).LastMessagePreview);
        var bobMsgsAfterDel = (await bobClient.GetFromJsonAsync<List<MessageDto>>($"/api/conversations/{conv.Id}/messages", JsonOptions))!;
        Assert.DoesNotContain(bobMsgsAfterDel, m => m.Id == sent[3].Id);
    }

    [Fact]
    public async Task SignalR_receives_post_commit_messageCreated_messageRead_and_messageDeleted_events()
    {
        var (aliceId, _, aliceToken) = await RegisterAndLoginAsync("rt_a");
        var (bobId, bobUsername, bobToken) = await RegisterAndLoginAsync("rt_b");
        await AddFriendshipAsync(aliceId, bobId);

        using var aliceClient = CreateAuthedClient(aliceToken);
        using var bobClient = CreateAuthedClient(bobToken);
        var conv = await CreateConversationAsync(aliceClient, bobUsername);

        var createdTcs = new TaskCompletionSource<MessageCreatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readTcs = new TaskCompletionSource<MessageReadEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletedTcs = new TaskCompletionSource<MessageDeletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var bobHub = CreateHubConnection(bobToken);
        bobHub.On<MessageCreatedEvent>("messageCreated", ev => createdTcs.TrySetResult(ev));
        bobHub.On<MessageReadEvent>("messageRead", ev => readTcs.TrySetResult(ev));
        bobHub.On<MessageDeletedEvent>("messageDeleted", ev => deletedTcs.TrySetResult(ev));
        await bobHub.StartAsync();
        Assert.Equal("pong", await bobHub.InvokeAsync<string>("Ping"));

        var sendResp = await aliceClient.PostAsJsonAsync(
            $"/api/conversations/{conv.Id}/messages",
            new { idempotencyKey = Guid.NewGuid(), content = "Real-time hello", messageType = 0 });
        Assert.Equal(HttpStatusCode.Created, sendResp.StatusCode);
        var sentMsg = (await sendResp.Content.ReadFromJsonAsync<MessageDto>(JsonOptions))!;

        var createdEv = await createdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(conv.Id, createdEv.ConversationId);
        Assert.Equal(sentMsg.Id, createdEv.Message.Id);
        Assert.Equal("Real-time hello", createdEv.Message.Content);
        Assert.Equal(1, createdEv.UnreadCount);

        var readResp = await bobClient.PostAsJsonAsync($"/api/conversations/{conv.Id}/read", new { lastReadMessageId = sentMsg.Id });
        readResp.EnsureSuccessStatusCode();
        var readEv = await readTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(conv.Id, readEv.ConversationId);
        Assert.Equal(bobId, readEv.ReaderUserId);
        Assert.Equal(sentMsg.Id, readEv.LastReadMessageId);
        Assert.Equal(0, readEv.UnreadCount);

        var delResp = await aliceClient.DeleteAsync($"/api/conversations/{conv.Id}/messages/{sentMsg.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        var delEv = await deletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(conv.Id, delEv.ConversationId);
        Assert.Equal(sentMsg.Id, delEv.MessageId);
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

    private async Task<ConversationDetailDto> CreateConversationAsync(HttpClient client, string peerUsername)
    {
        var resp = await client.PostAsJsonAsync("/api/conversations", new { username = peerUsername });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ConversationDetailDto>(JsonOptions))!;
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

    private async Task AddFriendshipAsync(Guid a, Guid b)
    {
        var (low, high) = DirectPairKey.Order(a, b);
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        db.Friendships.Add(new Friendship { UserLowId = low, UserHighId = high, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private async Task AddBlockAsync(Guid blockerId, Guid blockedId)
    {
        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        db.BlockedUsers.Add(new BlockedUser { BlockerId = blockerId, BlockedId = blockedId, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private sealed record UserSummaryPayload(Guid Id, string Username);
    private sealed record TokenPairPayload(string AccessToken, string RefreshToken);
}
