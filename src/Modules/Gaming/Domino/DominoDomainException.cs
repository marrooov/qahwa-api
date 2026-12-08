namespace Qahwa.Modules.Gaming.Domino;

public sealed class DominoDomainException : Exception
{
    public string ErrorCode { get; }
    public int StatusCode { get; }

    public DominoDomainException(string errorCode, string message, int statusCode = 400)
        : base(message)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }
}