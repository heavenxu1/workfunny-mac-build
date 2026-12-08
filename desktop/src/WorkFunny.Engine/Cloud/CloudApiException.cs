using System.Net;

namespace WorkFunny.Engine.Cloud;

public sealed class CloudApiException : Exception
{
    public CloudApiException(HttpStatusCode statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public HttpStatusCode StatusCode { get; }
    public string ErrorCode { get; }
}
