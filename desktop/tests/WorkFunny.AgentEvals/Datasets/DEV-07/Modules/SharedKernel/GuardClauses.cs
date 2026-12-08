namespace Enterprise.SharedKernel;
public static class GuardClauses { public static string NotBlank(string? v, string name) => string.IsNullOrWhiteSpace(v) ? throw new ArgumentException(name) : v.Trim(); }
