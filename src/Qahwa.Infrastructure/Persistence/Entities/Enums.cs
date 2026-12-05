namespace Qahwa.Infrastructure.Persistence.Entities;

// Enum values MUST match the COMMENT ON COLUMN mappings in database/init/01_schema.sql
// (spec invariant #12): the database CHECK constraints are authoritative.

public enum VerificationPurpose : short
{
    EmailVerification = 1,
    PasswordReset = 2,
}

public enum PresenceStatus : short
{
    Offline = 0,
    Online = 1,
    InGame = 2,
}

public enum FriendRequestStatus : short
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2,
    Cancelled = 3,
}

public enum ConversationType : short
{
    Direct = 0,
    Group = 1,
}

public enum MessageType : short
{
    Text = 0,
    GameInviteCard = 1,
    SystemNotice = 2,
}

public enum NotificationType : short
{
    FriendRequest = 1,
    FriendAccepted = 2,
    GameInvite = 3,
    MatchResult = 4,
    LevelUp = 5,
}

public enum GameType : short
{
    Chess = 1,
    Domino = 2,
}

public enum RoomVisibility : short
{
    Private = 0,
    Public = 1,
    Matchmaking = 2,
}

public enum RoomStatus : short
{
    Waiting = 0,
    Ready = 1,
    InProgress = 2,
    Completed = 3,
    Expired = 4,
}

public enum MatchStatus : short
{
    Active = 1,
    Completed = 2,
    Aborted = 3,
}

public enum TerminationReason : short
{
    Checkmate = 1,
    DominoOut = 2,
    BlockedPips = 3,
    Resignation = 4,
    Timeout = 5,
    DisconnectForfeit = 6,
    DrawAgreement = 7,
    Stalemate = 8,
}

public enum XpSourceType : short
{
    MatchWin = 1,
    MatchDraw = 2,
    MatchLoss = 3,
    DailyBonus = 4,
    AdminAdjustment = 5,
}
