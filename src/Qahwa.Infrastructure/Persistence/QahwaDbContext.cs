using System.Net;
using Microsoft.EntityFrameworkCore;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Infrastructure.Persistence;

/// <summary>
/// Single canonical context for all 25 tables. EF is the ordinary read/write path;
/// the schema itself is defined by database/init/01_schema.sql (never by EF migrations).
/// </summary>
public class QahwaDbContext : DbContext
{
    public QahwaDbContext(DbContextOptions<QahwaDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<VerificationCode> VerificationCodes => Set<VerificationCode>();
    public DbSet<UserPresence> UserPresence => Set<UserPresence>();
    public DbSet<Friendship> Friendships => Set<Friendship>();
    public DbSet<FriendRequest> FriendRequests => Set<FriendRequest>();
    public DbSet<BlockedUser> BlockedUsers => Set<BlockedUser>();
    public DbSet<UserConnection> UserConnections => Set<UserConnection>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationParticipant> ConversationParticipants => Set<ConversationParticipant>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<MessageHiddenFor> MessageHiddenFor => Set<MessageHiddenFor>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<GameRoom> GameRooms => Set<GameRoom>();
    public DbSet<RoomParticipant> RoomParticipants => Set<RoomParticipant>();
    public DbSet<GameMatch> GameMatches => Set<GameMatch>();
    public DbSet<ChessGameState> ChessGameStates => Set<ChessGameState>();
    public DbSet<DominoGameState> DominoGameStates => Set<DominoGameState>();
    public DbSet<MatchMove> MatchMoves => Set<MatchMove>();
    public DbSet<MatchResult> MatchResults => Set<MatchResult>();
    public DbSet<PlayerStatistic> PlayerStatistics => Set<PlayerStatistic>();
    public DbSet<GameRating> GameRatings => Set<GameRating>();
    public DbSet<XpTransaction> XpTransactions => Set<XpTransaction>();
    public DbSet<LevelDefinition> LevelDefinitions => Set<LevelDefinition>();
    public DbSet<MatchmakingQueueEntry> MatchmakingQueue => Set<MatchmakingQueueEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema("qahwa");
        ConfigureIdentity(modelBuilder);
        ConfigurePresence(modelBuilder);
        ConfigureSocial(modelBuilder);
        ConfigureMessaging(modelBuilder);
        ConfigureGaming(modelBuilder);
        ConfigureProgression(modelBuilder);
        ApplySnakeCaseColumnNames(modelBuilder);
    }

    // The canonical PostgreSQL schema is snake_case. EF does not apply this convention by
    // default, so make it explicit rather than relying on provider-specific assumptions.
    private static void ApplySnakeCaseColumnNames(ModelBuilder modelBuilder)
    {
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
            property.SetColumnName(ToSnakeCase(property.Name));
    }

    private static string ToSnakeCase(string value) => string.Concat(value.Select((character, index) =>
        index > 0 && char.IsUpper(character) ? "_" + char.ToLowerInvariant(character) : char.ToLowerInvariant(character).ToString()));

    private static void ConfigureIdentity(ModelBuilder mb)
    {
        mb.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(u => u.Id);
            e.Property(u => u.Id).ValueGeneratedNever();
            e.Property(u => u.Username).IsRequired().HasMaxLength(50).HasColumnType("character varying(50)");
            e.Property(u => u.NormalizedUsername).IsRequired().HasMaxLength(50).HasColumnType("character varying(50)");
            e.Property(u => u.DisplayName).IsRequired().HasMaxLength(100).HasColumnType("character varying(100)");
            e.Property(u => u.Email).IsRequired().HasMaxLength(254).HasColumnType("character varying(254)");
            e.Property(u => u.NormalizedEmail).IsRequired().HasMaxLength(254).HasColumnType("character varying(254)");
            e.Property(u => u.EmailVerified).IsRequired();
            e.Property(u => u.PasswordHash).IsRequired().HasMaxLength(256).HasColumnType("character varying(256)");
            e.Property(u => u.AvatarKey).HasMaxLength(512).HasColumnType("character varying(512)");
            e.Property(u => u.AvatarVersion).IsRequired();
            e.Property(u => u.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(u => u.UpdatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(u => u.NormalizedUsername).IsUnique().HasDatabaseName("uq_users_normalized_username");
            e.HasIndex(u => u.NormalizedEmail).IsUnique().HasDatabaseName("uq_users_normalized_email");
            e.HasIndex(u => new { u.Email, u.EmailVerified }).IsUnique()
                .HasFilter("email_verified = true").HasDatabaseName("uq_users_email_verified");
        });

        mb.Entity<UserSession>(e =>
        {
            e.ToTable("user_sessions");
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.UserId).IsRequired();
            e.Property(s => s.DeviceName).HasMaxLength(255).HasColumnType("character varying(255)");
            e.Property(s => s.IpAddress).HasColumnType("inet");
            e.Property(s => s.UserAgent).HasMaxLength(512).HasColumnType("character varying(512)");
            e.Property(s => s.IsRevoked).IsRequired();
            e.Property(s => s.RevokedAt).HasColumnType("timestamp with time zone");
            e.Property(s => s.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(s => s.LastActiveAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(s => s.UserId).HasDatabaseName("ix_user_sessions_user_id");
            e.HasIndex(s => new { s.UserId, s.IsRevoked }).HasDatabaseName("ix_user_sessions_user_id_is_revoked");
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_user_sessions_user_id");
        });

        mb.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedNever();
            e.Property(t => t.SessionId).IsRequired();
            e.Property(t => t.TokenHash).IsRequired().IsFixedLength().HasMaxLength(64).HasColumnType("character(64)");
            e.Property(t => t.ExpiresAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(t => t.UsedAt).HasColumnType("timestamp with time zone");
            e.Property(t => t.RevokedAt).HasColumnType("timestamp with time zone");
            e.Property(t => t.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(t => t.TokenHash).IsUnique().HasDatabaseName("uq_refresh_tokens_token_hash");
            e.HasIndex(t => t.SessionId).HasDatabaseName("ix_refresh_tokens_session_id");
            e.HasOne(t => t.Session).WithMany().HasForeignKey(t => t.SessionId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_refresh_tokens_session_id");
            e.HasOne(t => t.ReplacedByToken).WithMany().HasForeignKey(t => t.ReplacedByTokenId)
                .OnDelete(DeleteBehavior.SetNull).HasConstraintName("fk_refresh_tokens_replaced_by");
        });

        mb.Entity<VerificationCode>(e =>
        {
            e.ToTable("verification_codes");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.UserId).IsRequired();
            e.Property(c => c.Purpose).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(c => c.CodeHash).IsRequired().IsFixedLength().HasMaxLength(64).HasColumnType("character(64)");
            e.Property(c => c.AttemptCount).IsRequired().HasColumnType("smallint");
            e.Property(c => c.ExpiresAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(c => c.ConsumedAt).HasColumnType("timestamp with time zone");
            e.Property(c => c.RevokedAt).HasColumnType("timestamp with time zone");
            e.Property(c => c.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(c => c.UserId).HasDatabaseName("ix_verification_codes_user_id");
            e.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_verification_codes_user_id");
        });
    }

    private static void ConfigurePresence(ModelBuilder mb)
    {
        mb.Entity<UserPresence>(e =>
        {
            e.ToTable("user_presence");
            e.HasKey(p => p.UserId);
            e.Property(p => p.UserId).ValueGeneratedNever();
            e.Property(p => p.PresenceStatus).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(p => p.LastSeenAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(p => p.UpdatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(p => p.PresenceStatus).HasDatabaseName("ix_user_presence_presence_status");
            e.HasIndex(p => p.LastSeenAt).HasDatabaseName("ix_user_presence_last_seen_at");
            e.HasOne(p => p.User).WithOne().HasForeignKey<UserPresence>(p => p.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_user_presence_user_id");
        });
    }

    private static void ConfigureSocial(ModelBuilder mb)
    {
        mb.Entity<Friendship>(e =>
        {
            e.ToTable("friendships");
            e.HasKey(f => new { f.UserLowId, f.UserHighId });
            e.Property(f => f.UserLowId).ValueGeneratedNever();
            e.Property(f => f.UserHighId).ValueGeneratedNever();
            e.Property(f => f.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(f => f.UserLowId).HasDatabaseName("ix_friendships_user_low_id");
            e.HasIndex(f => f.UserHighId).HasDatabaseName("ix_friendships_user_high_id");
            e.HasOne(f => f.UserLow).WithMany().HasForeignKey(f => f.UserLowId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_friendships_user_low_id");
            e.HasOne(f => f.UserHigh).WithMany().HasForeignKey(f => f.UserHighId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_friendships_user_high_id");
        });

        mb.Entity<FriendRequest>(e =>
        {
            e.ToTable("friend_requests");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.RequesterId).IsRequired();
            e.Property(r => r.AddresseeId).IsRequired();
            e.Property(r => r.Status).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(r => r.RespondedAt).HasColumnType("timestamp with time zone");
            e.HasIndex(r => new { r.RequesterId, r.AddresseeId }).HasDatabaseName("ix_friend_requests_requester_addressee");
            e.HasIndex(r => new { r.AddresseeId, r.Status }).HasDatabaseName("ix_friend_requests_addressee_status");
            e.HasIndex(r => r.Status).HasDatabaseName("ix_friend_requests_status");
            e.HasOne(r => r.Requester).WithMany().HasForeignKey(r => r.RequesterId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_friend_requests_requester_id");
            e.HasOne(r => r.Addressee).WithMany().HasForeignKey(r => r.AddresseeId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_friend_requests_addressee_id");
        });

        mb.Entity<BlockedUser>(e =>
        {
            e.ToTable("blocked_users");
            e.HasKey(b => new { b.BlockerId, b.BlockedId });
            e.Property(b => b.BlockerId).ValueGeneratedNever();
            e.Property(b => b.BlockedId).ValueGeneratedNever();
            e.Property(b => b.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(b => b.BlockerId).HasDatabaseName("ix_blocked_users_blocker_id");
            e.HasOne(b => b.Blocker).WithMany().HasForeignKey(b => b.BlockerId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_blocked_users_blocker_id");
            e.HasOne(b => b.Blocked).WithMany().HasForeignKey(b => b.BlockedId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_blocked_users_blocked_id");
        });

        mb.Entity<UserConnection>(e =>
        {
            e.ToTable("user_connections");
            e.HasKey(c => c.ConnectionId);
            e.Property(c => c.ConnectionId).HasMaxLength(64).HasColumnType("character varying(64)");
            e.Property(c => c.UserId).IsRequired();
            e.Property(c => c.ConnectedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(c => c.UserId).HasDatabaseName("ix_user_connections_user_id");
            e.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("user_connections_user_id_fkey");
            e.HasOne(c => c.Session).WithMany().HasForeignKey(c => c.SessionId)
                .OnDelete(DeleteBehavior.SetNull).HasConstraintName("user_connections_session_id_fkey");
            e.HasOne(c => c.ActiveRoom).WithMany().HasForeignKey(c => c.ActiveRoomId)
                .OnDelete(DeleteBehavior.SetNull).HasConstraintName("fk_user_connections_active_room");
        });
    }

    private static void ConfigureMessaging(ModelBuilder mb)
    {
        mb.Entity<Conversation>(e =>
        {
            e.ToTable("conversations");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.ConversationType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(c => c.DirectPairKey).HasColumnType("text");
            e.Property(c => c.LastMessageId);
            e.Property(c => c.LastMessageAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(c => c.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(c => c.DirectPairKey).IsUnique().HasDatabaseName("uq_conversations_direct_pair");
        });

        mb.Entity<ConversationParticipant>(e =>
        {
            e.ToTable("conversation_participants");
            e.HasKey(p => new { p.ConversationId, p.UserId });
            e.Property(p => p.ConversationId).ValueGeneratedNever();
            e.Property(p => p.UserId).ValueGeneratedNever();
            e.Property(p => p.LastReadMessageId);
            e.Property(p => p.LastReadAt).HasColumnType("timestamp with time zone");
            e.Property(p => p.UnreadCount).IsRequired();
            e.Property(p => p.JoinedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(p => p.UserId).HasDatabaseName("ix_conv_participants_user_id");
            e.HasOne(p => p.Conversation).WithMany(c => c.Participants).HasForeignKey(p => p.ConversationId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_conversation_participants_conversation_id");
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_conversation_participants_user_id");
        });

        mb.Entity<Message>(e =>
        {
            e.ToTable("messages");
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).ValueGeneratedNever();
            e.Property(m => m.ConversationId).IsRequired();
            e.Property(m => m.SenderId).IsRequired();
            e.Property(m => m.IdempotencyKey).IsRequired();
            e.Property(m => m.MessageType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(m => m.Content).IsRequired().HasColumnType("text");
            e.Property(m => m.Metadata).HasColumnType("jsonb");
            e.Property(m => m.DeliveredAt).HasColumnType("timestamp with time zone");
            e.Property(m => m.ReadAt).HasColumnType("timestamp with time zone");
            e.Property(m => m.DeletedForEveryoneAt).HasColumnType("timestamp with time zone");
            e.Property(m => m.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(m => new { m.SenderId, m.IdempotencyKey }).IsUnique().HasDatabaseName("ux_messages_sender_idempotency");
            e.HasIndex(m => new { m.ConversationId, m.Id }).IsUnique().HasDatabaseName("ux_messages_conv_id");
            e.HasOne(m => m.Conversation).WithMany().HasForeignKey(m => m.ConversationId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_messages_conversation_id");
            e.HasOne(m => m.Sender).WithMany().HasForeignKey(m => m.SenderId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_messages_sender_id");
        });

        mb.Entity<MessageHiddenFor>(e =>
        {
            e.ToTable("message_hidden_for");
            e.HasKey(h => new { h.MessageId, h.UserId });
            e.Property(h => h.MessageId).ValueGeneratedNever();
            e.Property(h => h.UserId).ValueGeneratedNever();
            e.HasIndex(h => h.UserId).HasDatabaseName("ix_message_hidden_for_user");
            e.HasOne(h => h.Message).WithMany().HasForeignKey(h => h.MessageId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_message_hidden_for_message_id");
            e.HasOne(h => h.User).WithMany().HasForeignKey(h => h.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_message_hidden_for_user_id");
        });

        mb.Entity<Notification>(e =>
        {
            e.ToTable("notifications");
            e.HasKey(n => n.Id);
            e.Property(n => n.Id).ValueGeneratedNever();
            e.Property(n => n.UserId).IsRequired();
            e.Property(n => n.Type).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(n => n.ActorId);
            e.Property(n => n.Payload).IsRequired().HasColumnType("jsonb");
            e.Property(n => n.IsRead).IsRequired();
            e.Property(n => n.ReadAt).HasColumnType("timestamp with time zone");
            e.Property(n => n.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(n => new { n.UserId, n.CreatedAt }).HasDatabaseName("ix_notifications_user_all");
            e.HasIndex(n => new { n.UserId, n.CreatedAt }).HasDatabaseName("ix_notifications_user_unread")
                .HasFilter("is_read = false");
            e.HasIndex(n => n.ActorId).HasDatabaseName("ix_notifications_actor");
            e.HasOne(n => n.User).WithMany().HasForeignKey(n => n.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("notifications_user_id_fkey");
        });
    }

    private static void ConfigureGaming(ModelBuilder mb)
    {
        mb.Entity<GameRoom>(e =>
        {
            e.ToTable("game_rooms");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.RoomCode).IsRequired().HasColumnType("text");
            e.Property(r => r.GameType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.Visibility).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.Status).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.HostUserId).IsRequired();
            e.Property(r => r.MaxPlayers).IsRequired().HasColumnType("smallint");
            e.Property(r => r.Settings).IsRequired().HasColumnType("jsonb");
            e.Property(r => r.ExpiresAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(r => r.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(r => r.RoomCode).IsUnique().HasDatabaseName("uq_game_rooms_room_code");
            e.HasIndex(r => new { r.GameType, r.CreatedAt }).HasDatabaseName("ix_game_rooms_public_waiting")
                .HasFilter("visibility = 1 AND status = 0");
            e.HasIndex(r => r.HostUserId).HasDatabaseName("ix_game_rooms_host_user");
            e.HasIndex(r => r.ExpiresAt).HasDatabaseName("ix_game_rooms_expires")
                .HasFilter("status IN (0, 1, 2)");
            e.HasOne(r => r.HostUser).WithMany().HasForeignKey(r => r.HostUserId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("game_rooms_host_user_id_fkey");
        });

        mb.Entity<RoomParticipant>(e =>
        {
            e.ToTable("room_participants");
            e.HasKey(p => new { p.RoomId, p.UserId });
            e.Property(p => p.RoomId).ValueGeneratedNever();
            e.Property(p => p.UserId).ValueGeneratedNever();
            e.Property(p => p.SeatIndex).IsRequired().HasColumnType("smallint");
            e.Property(p => p.IsReady).IsRequired();
            e.Property(p => p.JoinedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(p => new { p.RoomId, p.SeatIndex }).IsUnique().HasDatabaseName("uq_room_participants_seat");
            e.HasIndex(p => p.UserId).HasDatabaseName("ix_room_participants_user");
            e.HasOne(p => p.Room).WithMany(r => r.Participants).HasForeignKey(p => p.RoomId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("room_participants_room_id_fkey");
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("room_participants_user_id_fkey");
        });

        mb.Entity<GameMatch>(e =>
        {
            e.ToTable("game_matches");
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).ValueGeneratedNever();
            e.Property(m => m.RoomId).IsRequired();
            e.Property(m => m.GameType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(m => m.PlayerOneId).IsRequired();
            e.Property(m => m.PlayerTwoId).IsRequired();
            e.Property(m => m.Status).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(m => m.CurrentTurnUserId);
            e.Property(m => m.MoveCount).IsRequired();
            e.Property(m => m.IsSettled).IsRequired();
            e.Property(m => m.StartedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(m => m.EndedAt).HasColumnType("timestamp with time zone");
            e.HasIndex(m => m.RoomId).HasDatabaseName("ix_game_matches_room_id");
            e.HasIndex(m => new { m.PlayerOneId, m.StartedAt }).HasDatabaseName("ix_game_matches_p1_started");
            e.HasIndex(m => new { m.PlayerTwoId, m.StartedAt }).HasDatabaseName("ix_game_matches_p2_started");
            e.HasIndex(m => m.CurrentTurnUserId).HasDatabaseName("ix_game_matches_current_turn");
            e.HasOne(m => m.Room).WithMany().HasForeignKey(m => m.RoomId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("game_matches_room_id_fkey");
            e.HasOne(m => m.PlayerOne).WithMany().HasForeignKey(m => m.PlayerOneId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("game_matches_player_one_id_fkey");
            e.HasOne(m => m.PlayerTwo).WithMany().HasForeignKey(m => m.PlayerTwoId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("game_matches_player_two_id_fkey");
            e.HasOne(m => m.CurrentTurnUser).WithMany().HasForeignKey(m => m.CurrentTurnUserId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("game_matches_current_turn_user_id_fkey");
        });

        mb.Entity<ChessGameState>(e =>
        {
            e.ToTable("chess_game_states");
            e.HasKey(s => s.MatchId);
            e.Property(s => s.MatchId).ValueGeneratedNever();
            e.Property(s => s.CurrentFen).IsRequired().HasColumnType("text");
            e.Property(s => s.WhiteTimeRemainingMs).IsRequired();
            e.Property(s => s.BlackTimeRemainingMs).IsRequired();
            e.Property(s => s.LastMoveAt).IsRequired().HasColumnType("timestamp with time zone");
            e.Property(s => s.DrawOfferedByUserId);
            e.Property(s => s.IsCheck).IsRequired();
            e.HasIndex(s => s.DrawOfferedByUserId).HasDatabaseName("ix_chess_draw_offered_by");
            e.HasOne(s => s.Match).WithOne().HasForeignKey<ChessGameState>(s => s.MatchId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("chess_game_states_match_id_fkey");
            e.HasOne(s => s.DrawOfferedByUser).WithMany().HasForeignKey(s => s.DrawOfferedByUserId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("chess_game_states_draw_offered_by_user_id_fkey");
        });

        mb.Entity<DominoGameState>(e =>
        {
            e.ToTable("domino_game_states");
            e.HasKey(s => s.MatchId);
            e.Property(s => s.MatchId).ValueGeneratedNever();
            e.Property(s => s.RuleSet).IsRequired().HasColumnType("text");
            e.Property(s => s.PlayerOneHand).IsRequired().HasColumnType("jsonb");
            e.Property(s => s.PlayerTwoHand).IsRequired().HasColumnType("jsonb");
            e.Property(s => s.Boneyard).IsRequired().HasColumnType("jsonb");
            e.Property(s => s.BoardChain).IsRequired().HasColumnType("jsonb");
            e.Property(s => s.LeftOpenEnd).HasColumnType("smallint");
            e.Property(s => s.RightOpenEnd).HasColumnType("smallint");
            e.Property(s => s.ConsecutivePasses).IsRequired().HasColumnType("smallint");
            e.HasOne(s => s.Match).WithOne().HasForeignKey<DominoGameState>(s => s.MatchId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("domino_game_states_match_id_fkey");
        });

        mb.Entity<MatchMove>(e =>
        {
            e.ToTable("match_moves");
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).ValueGeneratedNever();
            e.Property(m => m.MatchId).IsRequired();
            e.Property(m => m.MoveNumber).IsRequired();
            e.Property(m => m.PlayerId).IsRequired();
            e.Property(m => m.MoveNotation).IsRequired().HasColumnType("text");
            e.Property(m => m.StateSnapshot).HasColumnType("text");
            e.Property(m => m.PlayedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(m => new { m.MatchId, m.MoveNumber }).IsUnique().HasDatabaseName("uq_match_moves_number");
            e.HasIndex(m => m.PlayerId).HasDatabaseName("ix_match_moves_player");
            e.HasOne(m => m.Match).WithMany().HasForeignKey(m => m.MatchId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("match_moves_match_id_fkey");
            e.HasOne(m => m.Player).WithMany().HasForeignKey(m => m.PlayerId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("match_moves_player_id_fkey");
        });

        mb.Entity<MatchmakingQueueEntry>(e =>
        {
            e.ToTable("matchmaking_queue");
            e.HasKey(q => q.UserId);
            e.Property(q => q.UserId).ValueGeneratedNever();
            e.Property(q => q.GameType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(q => q.JoinedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(q => new { q.GameType, q.JoinedAt }).HasDatabaseName("ix_matchmaking_queue_game_joined");
            e.HasOne(q => q.User).WithOne().HasForeignKey<MatchmakingQueueEntry>(q => q.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("matchmaking_queue_user_id_fkey");
        });

        mb.Entity<MatchResult>(e =>
        {
            e.ToTable("match_results");
            e.HasKey(r => r.MatchId);
            e.Property(r => r.MatchId).ValueGeneratedNever();
            e.Property(r => r.WinnerId);
            e.Property(r => r.LoserId);
            e.Property(r => r.IsDraw).IsRequired();
            e.Property(r => r.TerminationReason).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.DurationSeconds).IsRequired();
            e.Property(r => r.P1RatingBefore).IsRequired();
            e.Property(r => r.P1RatingAfter).IsRequired();
            e.Property(r => r.P2RatingBefore).IsRequired();
            e.Property(r => r.P2RatingAfter).IsRequired();
            e.Property(r => r.P1XpAwarded).IsRequired();
            e.Property(r => r.P2XpAwarded).IsRequired();
            e.Property(r => r.RecordedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(r => r.WinnerId).HasDatabaseName("ix_match_results_winner");
            e.HasIndex(r => r.LoserId).HasDatabaseName("ix_match_results_loser");
            e.HasOne(r => r.Match).WithOne().HasForeignKey<MatchResult>(r => r.MatchId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("match_results_match_id_fkey");
            e.HasOne(r => r.Winner).WithMany().HasForeignKey(r => r.WinnerId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("match_results_winner_id_fkey");
            e.HasOne(r => r.Loser).WithMany().HasForeignKey(r => r.LoserId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("match_results_loser_id_fkey");
        });
    }

    private static void ConfigureProgression(ModelBuilder mb)
    {
        mb.Entity<PlayerStatistic>(e =>
        {
            e.ToTable("player_statistics");
            e.HasKey(s => s.UserId);
            e.Property(s => s.UserId).ValueGeneratedNever();
            e.Property(s => s.PlayerLevel).IsRequired();
            e.Property(s => s.TotalXp).IsRequired();
            e.Property(s => s.TotalWins).IsRequired();
            e.Property(s => s.TotalLosses).IsRequired();
            e.Property(s => s.TotalDraws).IsRequired();
            e.Property(s => s.TotalGamesPlayed).IsRequired();
            e.Property(s => s.UpdatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasOne(s => s.User).WithOne().HasForeignKey<PlayerStatistic>(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("player_statistics_user_id_fkey");
        });

        mb.Entity<GameRating>(e =>
        {
            e.ToTable("game_ratings");
            e.HasKey(r => new { r.UserId, r.GameType });
            e.Property(r => r.UserId).ValueGeneratedNever();
            e.Property(r => r.GameType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(r => r.Rating).IsRequired();
            e.Property(r => r.PeakRating).IsRequired();
            e.Property(r => r.Wins).IsRequired();
            e.Property(r => r.Losses).IsRequired();
            e.Property(r => r.Draws).IsRequired();
            e.Property(r => r.GamesPlayed).IsRequired();
            e.Property(r => r.UpdatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(r => r.GameType).HasDatabaseName("ix_game_ratings_game_type");
            e.HasIndex(r => new { r.GameType, r.Rating }).HasDatabaseName("ix_game_ratings_game_type_rating");
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("game_ratings_user_id_fkey");
        });

        mb.Entity<XpTransaction>(e =>
        {
            e.ToTable("xp_transactions");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedNever();
            e.Property(t => t.UserId).IsRequired();
            e.Property(t => t.MatchId);
            e.Property(t => t.SourceType).IsRequired().HasConversion<short>().HasColumnType("smallint");
            e.Property(t => t.XpDelta).IsRequired();
            e.Property(t => t.XpAfter).IsRequired();
            e.Property(t => t.CreatedAt).IsRequired().HasColumnType("timestamp with time zone");
            e.HasIndex(t => new { t.UserId, t.MatchId }).IsUnique()
                .HasFilter("match_id IS NOT NULL").HasDatabaseName("ux_xp_transactions_user_match");
            e.HasIndex(t => new { t.UserId, t.CreatedAt }).HasDatabaseName("ix_xp_transactions_user_created");
            e.HasIndex(t => t.MatchId).HasDatabaseName("ix_xp_transactions_match_id");
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("xp_transactions_user_id_fkey");
            e.HasOne(t => t.Match).WithMany().HasForeignKey(t => t.MatchId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("xp_transactions_match_id_fkey");
        });

        mb.Entity<LevelDefinition>(e =>
        {
            e.ToTable("level_definitions");
            e.HasKey(l => l.Level);
            e.Property(l => l.Level).ValueGeneratedNever();
            e.Property(l => l.RequiredTotalXp).IsRequired();
            e.Property(l => l.Title).HasColumnType("text");
            e.HasIndex(l => l.RequiredTotalXp).IsUnique().HasDatabaseName("level_definitions_required_total_xp_key");
        });
    }
}
