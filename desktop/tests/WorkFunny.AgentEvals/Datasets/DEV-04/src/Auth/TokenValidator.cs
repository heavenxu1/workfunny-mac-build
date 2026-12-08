namespace Platform.Auth;

public sealed record AuthPrincipal(string UserId, string TenantId, DateTimeOffset ExpiresAtUtc);

public sealed class TokenValidator
{
    private static readonly TimeSpan HardcodedSkew = TimeSpan.FromMinutes(30);

    public bool IsValid(AuthPrincipal principal, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(principal.UserId))
        {
            return false;
        }

        return principal.ExpiresAtUtc + HardcodedSkew > nowUtc;
    }
}