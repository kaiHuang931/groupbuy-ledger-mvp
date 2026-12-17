namespace GroupBuyLedger.Api.Domain;

/// <summary>
/// 明確的領域錯誤型別，由端點轉為一致的 RFC 7807 ProblemDetails，不洩漏內部實作細節。
/// </summary>
public sealed class DomainException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public DomainException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public static DomainException BadRequest(string errorCode, string message) =>
        new(StatusCodes.Status400BadRequest, errorCode, message);

    public static DomainException Unauthorized(string errorCode, string message) =>
        new(StatusCodes.Status401Unauthorized, errorCode, message);

    public static DomainException Forbidden(string errorCode, string message) =>
        new(StatusCodes.Status403Forbidden, errorCode, message);

    public static DomainException NotFound(string errorCode, string message) =>
        new(StatusCodes.Status404NotFound, errorCode, message);

    public static DomainException Conflict(string errorCode, string message) =>
        new(StatusCodes.Status409Conflict, errorCode, message);
}
