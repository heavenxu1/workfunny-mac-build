# Release Readiness & Cost Optimization Sync (2026-11-17)

- **Attendees**: Lin Wei (Staff Eng), Sun Tao (QA Lead), Zhao Min (Product)
- **Discussion**:
  - Reviewed 24-case evaluation rubric spanning Dev, Office, Hybrid, and SecurityGate pools.
  - Agreed that multi-step runs (>= 4 steps) must maintain Prompt Cache hit rate >= 50%.
- **Blockers**:
  - LibreOffice headless binary is optional on developer laptops; Tier 2 HTML fallback must remain self-contained.
- **Action Items**:
  1. [Sun Tao] Run 72-trial Replay baseline and archive `wave4-replay-baseline.json` by 2026-12-03.
  2. [Lin Wei] Wire `chat.creditsDegraded` fallback event for zero-credit graceful summary by 2026-12-01.