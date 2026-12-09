namespace WorkFunny.Contracts.Dto;

public sealed record AuthLoginRequest(
    string Email = "",
    string Password = "",
    string? Phone = null,
    string? Account = null);

public sealed record AuthSmsLoginRequest(
    string Phone,
    string SmsCode);

public sealed record AuthSendSmsCodeRequest(
    string Phone,
    string Purpose);

public sealed record AuthSendEmailCodeRequest(
    string Email,
    string Purpose);

public sealed record AuthResetPasswordRequest(
    string NewPassword,
    string? Email = null,
    string? EmailCode = null,
    string? Phone = null,
    string? SmsCode = null);

public sealed record AuthRegisterRequest(
    string? Email = null,
    string Password = "",
    string? DisplayName = null,
    string? EmailCode = null,
    string? Phone = null,
    string? SmsCode = null);

public sealed record RegistrationConfigDto(
    bool EmailVerificationRequired,
    bool EmailRegistrationEnabled = true,
    bool SmsRegistrationEnabled = false,
    bool SmsLoginEnabled = false,
    string? ActiveSmsProvider = null);

public sealed record AuthCodeSentDto(
    bool Sent = true);

public sealed record AuthUserDto(
    string Id,
    string Email,
    string DisplayName,
    string Role,
    string OrganizationId,
    string? OrganizationName = null,
    bool MustChangePassword = false,
    string? Phone = null);

public sealed record AuthSessionDto(
    string Token,
    AuthUserDto User,
    long? CreditsBalance = null,
    string? PlanCode = null,
    string? RefreshToken = null,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? RefreshExpiresAt = null);

public sealed record AuthStatusDto(
    bool Authenticated,
    AuthUserDto? User = null);
