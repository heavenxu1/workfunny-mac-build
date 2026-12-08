namespace WorkFunny.Contracts.Dto;

public sealed record BillingSummaryDto(
    string PlanCode,
    string PlanName,
    DateTimeOffset? ExpiresAt,
    long CreditsBalance,
    bool CheckedInToday,
    long NextCheckinCredits,
    long MonthlyCreditsLimit,
    DateTimeOffset? NearestLotExpiresAt = null,
    long NearestLotCredits = 0,
    long ExpiringSoonCredits = 0);

public sealed record BillingCheckinResultDto(
    long AwardedCredits,
    long NewBalance,
    bool CheckedInToday,
    string? CheckinDate = null);

public sealed record ModelInfoDto(
    string Id,
    string DisplayName,
    decimal CreditMultiplier,
    string MinPlanCode,
    bool Accessible,
    decimal? InputCreditsPer1k = null,
    decimal? OutputCreditsPer1k = null,
    decimal? CachedInputRate = null,
    decimal? CacheWriteRate = null,
    int? DefaultMaxOutput = null);

public sealed record ModelListDto(
    IReadOnlyList<ModelInfoDto> Models);

public sealed record BillingRedeemCodeRequest(
    string Code);

public sealed record BillingRedeemResultDto(
    string Code,
    long CreditsAdded,
    long NewBalance,
    string Title,
    DateTimeOffset RedeemedAt);

public sealed record CustomerServiceContactDto(
    string Id,
    string ChannelType,
    string AccountName,
    string AccountIdVal,
    string? QrCodeUrl = null,
    string ServiceHours = "",
    string? Instructions = null,
    bool IsActive = true,
    int SortOrder = 0);
