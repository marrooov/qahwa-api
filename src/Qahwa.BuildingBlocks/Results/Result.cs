namespace Qahwa.BuildingBlocks.Results;

/// <summary>Outcome of an operation without a return value.</summary>
public class Result
{
    protected Result(bool isSuccess, Error? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public Error? Error { get; }

    public static Result Success() => new(true, null);
    public static Result Failure(Error error) => new(false, error ?? throw new ArgumentNullException(nameof(error)));
    public static Result Failure(string code, string message) => Failure(new Error(code, message));
}

/// <summary>Outcome of an operation that yields a value on success.</summary>
public class Result<T> : Result
{
    private Result(bool isSuccess, T? value, Error? error) : base(isSuccess, error) => Value = value;

    public T? Value { get; }

    public static Result<T> Success(T value) => new(true, value, null);
    public new static Result<T> Failure(Error error) => new(false, default, error ?? throw new ArgumentNullException(nameof(error)));
    public new static Result<T> Failure(string code, string message) => Failure(new Error(code, message));
}

/// <summary>Machine-readable error identity; messages are never surfaced verbatim to clients.</summary>
public sealed record Error(string Code, string Message);
