namespace Enterprise.Gateway.Middleware;

public sealed class RateLimitMiddleware
{
    public int RequestsPerMinute => 1200;
}