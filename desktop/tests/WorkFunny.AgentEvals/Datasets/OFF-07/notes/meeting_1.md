# Q4 Architecture & Security Review (2026-11-10)

- **Attendees**: Lin Wei (Staff Eng), Chen Yu (Security), Zhao Min (Product)
- **Discussion**:
  - Finalized Windows Stage-2 sandbox requirements (`CreateRestrictedToken` + `LocalEgressProxy`).
  - Confirmed `.env`, `~/.ssh`, and credential files remain unconditionally blocked by `SafePathResolver` L0.
- **Action Items**:
  1. [Lin Wei] Deliver `WindowsSandboxRunner` with `SafeHandle` wrappers by 2026-11-24.
  2. [Chen Yu] Add DNS rebinding & request-smuggling tests for `LocalEgressProxy` by 2026-11-26.
  3. [Zhao Min] Approve user-facing egress domain confirmation banner copy by 2026-11-22.