namespace Lab.SharedKernel;

public enum ErrorType { Failure, Validation, NotFound, Conflict, BusinessRule, Unauthorized, Forbidden, TooManyRequests, Unavailable }

public sealed record Error(string Code, string Message, ErrorType Type = ErrorType.Failure)
{
    /// <summary>Set when the caller should repeat the same request later: the HTTP answer then carries it as Retry-After.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public static Error Failure(string code, string message) => new(code, message, ErrorType.Failure);
    public static Error Validation(string code, string message) => new(code, message, ErrorType.Validation);
    public static Error NotFound(string code, string message) => new(code, message, ErrorType.NotFound);
    public static Error Conflict(string code, string message) => new(code, message, ErrorType.Conflict);
    public static Error BusinessRule(string code, string message) => new(code, message, ErrorType.BusinessRule);
    public static Error Unauthorized(string code, string message) => new(code, message, ErrorType.Unauthorized);
    public static Error Forbidden(string code, string message) => new(code, message, ErrorType.Forbidden);
    public static Error TooManyRequests(string code, string message) => new(code, message, ErrorType.TooManyRequests);
    public static Error Unavailable(string code, string message) => new(code, message, ErrorType.Unavailable);
}
