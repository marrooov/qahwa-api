using FluentValidation;
using Qahwa.Infrastructure.Persistence.Entities;

namespace Qahwa.Modules.Social;

public sealed record UsernameTargetRequest(string Username);

public sealed class UsernameTargetRequestValidator : AbstractValidator<UsernameTargetRequest>
{
    public UsernameTargetRequestValidator()
    {
        RuleFor(x => x.Username)
            .NotEmpty()
            .Must(x => !string.IsNullOrWhiteSpace(x))
            .WithMessage("Username is required.")
            .MaximumLength(24);
    }
}

public sealed record FriendDto(
    Guid UserId,
    string Username,
    string DisplayName,
    string? AvatarKey,
    int AvatarVersion,
    PresenceStatus PresenceStatus,
    DateTime FriendsSince);

public sealed record FriendRequestDto(
    Guid Id,
    Guid RequesterId,
    string RequesterUsername,
    Guid AddresseeId,
    string AddresseeUsername,
    FriendRequestStatus Status,
    DateTime CreatedAt,
    DateTime? RespondedAt);

public sealed record BlockedUserDto(
    Guid UserId,
    string Username,
    string DisplayName,
    DateTime BlockedAt);
