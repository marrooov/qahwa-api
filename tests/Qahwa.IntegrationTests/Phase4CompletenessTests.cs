using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qahwa.Infrastructure.Persistence;
using Qahwa.Infrastructure.Persistence.Entities;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Modules.Profiles;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>Phase 4 completion: social race safety and the avatar pipeline.</summary>
[Collection("postgres")]
public class Phase4CompletenessTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly QahwaApiFactory _factory;
    private readonly string _connectionString;

    public Phase4CompletenessTests(PostgresFixture postgres)
    {
        _connectionString = postgres.ConnectionString;
        _factory = new QahwaApiFactory(_connectionString);
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Concurrent_crossed_friend_requests_resolve_to_one_pending_request()
    {
        var alice = await RegisterAndLoginAsync("soc_a");
        var bob = await RegisterAndLoginAsync("soc_b");
        using var aliceClient = CreateAuthedClient(alice.AccessToken);
        using var bobClient = CreateAuthedClient(bob.AccessToken);

        var aliceSends = aliceClient.PostAsJsonAsync("/api/social/friends/requests", new { username = bob.Username });
        var bobSends = bobClient.PostAsJsonAsync("/api/social/friends/requests", new { username = alice.Username });
        var responses = await Task.WhenAll(aliceSends, bobSends);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var pending = await db.FriendRequests.AsNoTracking()
            .Where(r => r.Status == FriendRequestStatus.Pending
                        && ((r.RequesterId == alice.UserId && r.AddresseeId == bob.UserId)
                            || (r.RequesterId == bob.UserId && r.AddresseeId == alice.UserId)))
            .CountAsync();
        Assert.Equal(1, pending);
    }

    [Fact]
    public async Task Self_friend_request_and_self_block_are_400_before_locking()
    {
        var alice = await RegisterAndLoginAsync("self_a");
        using var client = CreateAuthedClient(alice.AccessToken);

        var friend = await client.PostAsJsonAsync("/api/social/friends/requests", new { username = alice.Username });
        Assert.Equal(HttpStatusCode.BadRequest, friend.StatusCode);

        var block = await client.PostAsJsonAsync("/api/social/blocks", new { username = alice.Username });
        Assert.Equal(HttpStatusCode.BadRequest, block.StatusCode);
    }

    [Fact]
    public async Task Block_cascade_removes_friendship_and_cancels_pending_requests()
    {
        var alice = await RegisterAndLoginAsync("casc_a");
        var bob = await RegisterAndLoginAsync("casc_b");
        using var client = CreateAuthedClient(alice.AccessToken);

        var request = await client.PostAsJsonAsync("/api/social/friends/requests", new { username = bob.Username });
        request.EnsureSuccessStatusCode();

        var block = await client.PostAsJsonAsync("/api/social/blocks", new { username = bob.Username });
        Assert.Equal(HttpStatusCode.OK, block.StatusCode);

        using var scope = _factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var (low, high) = Qahwa.Modules.Social.CanonicalPair.Order(alice.UserId, bob.UserId);
        Assert.False(await db.Friendships.AsNoTracking().AnyAsync(f => f.UserLowId == low && f.UserHighId == high));
        Assert.True(await db.FriendRequests.AsNoTracking()
            .AnyAsync(r => r.Status == FriendRequestStatus.Cancelled && r.RequesterId == alice.UserId && r.AddresseeId == bob.UserId));
    }

    // -----------------------------------------------------------------------
    // Avatar pipeline
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Avatar_upload_returns_501_when_storage_is_not_configured()
    {
        var alice = await RegisterAndLoginAsync("av501_a");
        using var client = CreateAuthedClient(alice.AccessToken);
        using var content = BuildImageForm(CreateJpeg(64, 64));

        var response = await client.PostAsync("/api/profiles/me/avatar", content);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
    }

    [Fact]
    public async Task Avatar_upload_converts_to_256_webp_strips_exif_and_bumps_version()
    {
        var storage = new FakeAvatarStorage();
        using var factory = new AvatarFactory(_connectionString, storage);
        var alice = await RegisterAndLoginAsync("avok_a", factory);
        using var client = CreateAuthedClient(alice.AccessToken, factory);

        using var content = BuildImageForm(CreateJpeg(640, 480, withExif: true));
        var response = await client.PostAsync("/api/profiles/me/avatar", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<AvatarUploadResponse>(JsonOptions))!;
        Assert.Equal($"avatars/{alice.UserId:D}/v2.webp", body.AvatarKey);
        Assert.Equal(2, body.AvatarVersion);
        Assert.NotNull(storage.Bytes);

        using var stored = Image.Load(storage.Bytes!);
        Assert.Equal(256, stored.Width);
        Assert.Equal(256, stored.Height);
        Assert.Null(stored.Metadata.ExifProfile);
        Assert.NotNull(storage.ObjectKey);

        using var scope = factory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QahwaDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == alice.UserId);
        Assert.Equal(body.AvatarKey, user.AvatarKey);
        Assert.Equal(2, user.AvatarVersion);
    }

    [Fact]
    public async Task Avatar_upload_larger_than_2mb_is_rejected()
    {
        var storage = new FakeAvatarStorage();
        using var factory = new AvatarFactory(_connectionString, storage);
        var alice = await RegisterAndLoginAsync("avbig_a", factory);
        using var client = CreateAuthedClient(alice.AccessToken, factory);

        var oversized = new byte[3 * 1024 * 1024];
        Random.Shared.NextBytes(oversized);
        using var content = BuildImageForm(oversized);

        var response = await client.PostAsync("/api/profiles/me/avatar", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Null(storage.Bytes);
    }

    private static byte[] CreateJpeg(int width, int height, bool withExif = false)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(180, 90, 40));
        if (withExif)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTime, "2020:01:01 00:00:00");
            exif.SetValue(ExifTag.Make, "QahwaCam");
            image.Metadata.ExifProfile = exif;
        }

        using var stream = new MemoryStream();
        image.SaveAsJpeg(stream, new JpegEncoder());
        return stream.ToArray();
    }

    private static MultipartFormDataContent BuildImageForm(byte[] bytes)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        content.Add(file, "file", "avatar.jpg");
        return content;
    }

    private HttpClient CreateAuthedClient(string token, WebApplicationFactory<Program>? factory = null)
    {
        var client = (factory ?? _factory).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(Guid UserId, string Username, string AccessToken)> RegisterAndLoginAsync(
        string prefix,
        WebApplicationFactory<Program>? factory = null)
    {
        var target = factory ?? _factory;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"{prefix}_{suffix}";
        var email = $"{username}@example.test";
        const string password = "CorrectHorseBatteryStaple!";

        using var client = target.CreateClient();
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

    /// <summary>Captures the converted WebP instead of calling Cloudflare R2.</summary>
    private sealed class FakeAvatarStorage : IAvatarStorage
    {
        public byte[]? Bytes { get; private set; }
        public string? ObjectKey { get; private set; }
        public bool IsConfigured => true;

        public async Task UploadWebpAsync(string objectKey, Stream webpStream, CancellationToken cancellationToken = default)
        {
            ObjectKey = objectKey;
            using var buffer = new MemoryStream();
            await webpStream.CopyToAsync(buffer, cancellationToken);
            Bytes = buffer.ToArray();
        }
    }

    /// <summary>Same host configuration as <see cref="QahwaApiFactory"/> with IAvatarStorage replaced.</summary>
    private sealed class AvatarFactory(string connectionString, IAvatarStorage storage) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:Qahwa", connectionString);
            builder.UseSetting("Jwt:Issuer", "qahwa-test");
            builder.UseSetting("Jwt:Audience", "qahwa-test-clients");
            builder.UseSetting("Jwt:SigningKey", new string('t', 48));
            builder.UseSetting("Environment", "Development");
            builder.UseSetting("Gaming:CleanupWorkerEnabled", "false");
            builder.ConfigureTestServices(services => services.AddSingleton(storage));
        }

        public IServiceScope CreateScope() => Services.CreateScope();
    }
}
