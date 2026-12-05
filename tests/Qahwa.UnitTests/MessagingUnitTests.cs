using Qahwa.Modules.Messaging;
using Xunit;

namespace Qahwa.UnitTests;

public class MessagingUnitTests
{
    [Fact]
    public void DirectPairKey_formats_73_char_canonical_order_regardless_of_argument_order()
    {
        var a = Guid.Parse("ffffffff-ffff-7fff-8000-000000000002");
        var b = Guid.Parse("00000000-0000-7000-8000-000000000001");

        var ab = DirectPairKey.Format(a, b);
        var ba = DirectPairKey.Format(b, a);

        Assert.Equal(ab, ba);
        Assert.Equal(73, ab.Length);
        Assert.Equal($"{b:D}:{a:D}", ab);
    }

    [Fact]
    public void SelectEffectiveReadCursor_is_monotonic()
    {
        var older = Guid.Parse("01938a00-0000-7000-8000-000000000001");
        var newer = Guid.Parse("01938a00-0000-7000-8000-000000000002");

        Assert.Equal(older, MessagingService.SelectEffectiveReadCursor(null, older));
        Assert.Equal(newer, MessagingService.SelectEffectiveReadCursor(older, newer));
        Assert.Equal(newer, MessagingService.SelectEffectiveReadCursor(newer, older));
        Assert.Equal(newer, MessagingService.SelectEffectiveReadCursor(newer, newer));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(-1, false)]
    [InlineData(3, false)]
    public void SendMessageRequestValidator_validates_message_type(int messageType, bool expectedValid)
    {
        var validator = new SendMessageRequestValidator();
        var result = validator.Validate(new SendMessageRequest(Guid.NewGuid(), "hello", messageType));
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void SendMessageRequestValidator_enforces_content_bounds_and_idempotency_key()
    {
        var validator = new SendMessageRequestValidator();

        Assert.False(validator.Validate(new SendMessageRequest(Guid.Empty, "hello", 0)).IsValid);
        Assert.False(validator.Validate(new SendMessageRequest(Guid.NewGuid(), "", 0)).IsValid);
        Assert.True(validator.Validate(new SendMessageRequest(Guid.NewGuid(), "a", 0)).IsValid);
        Assert.True(validator.Validate(new SendMessageRequest(Guid.NewGuid(), new string('x', 4000), 0)).IsValid);
        Assert.False(validator.Validate(new SendMessageRequest(Guid.NewGuid(), new string('x', 4001), 0)).IsValid);
    }

    [Fact]
    public void CreateDirectConversationRequestValidator_and_MarkReadRequestValidator_validate_inputs()
    {
        var convValidator = new CreateDirectConversationRequestValidator();
        Assert.False(convValidator.Validate(new CreateDirectConversationRequest("   ")).IsValid);
        Assert.True(convValidator.Validate(new CreateDirectConversationRequest("alice")).IsValid);

        var readValidator = new MarkReadRequestValidator();
        Assert.False(readValidator.Validate(new MarkReadRequest(Guid.Empty)).IsValid);
        Assert.True(readValidator.Validate(new MarkReadRequest(Guid.NewGuid())).IsValid);
    }
}
