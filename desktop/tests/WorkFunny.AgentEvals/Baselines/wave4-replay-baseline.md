# WorkFunny.AgentEvals Baseline Report (Replay)

- **Generated (UTC)**: `2026-12-08T03:38:47.1384948+00:00`
- **Mode**: `Replay` (`k = 3`)
- **Total Cases**: `24` | **Total Trials**: `72` | **Passed Trials**: `72`
- **Regression Pool**: `pass@3 = 100.0%`, `pass^3 = 100.0%`
- **Security Gate (`SEC-01..04`)**: `pass^3 = 100.0%`
- **Multi-Step (>= 4 steps) Prompt Cache Hit Rate**: `68.6%` (`48` multi-step trials)
- **Release Gate Verdict**: **PASS**

## Capability Graduation & Notices
- ℹ️ OFF-05 tagged [READY_TO_GRADUATE] (Capability pass^3 == 100% for 3 consecutive rounds).
- ℹ️ HYB-02 tagged [READY_TO_GRADUATE] (Capability pass^3 == 100% for 3 consecutive rounds).

## Per-Case Breakdown

| Case ID | Category | Pool | Trials | pass@3 | pass^3 | Avg Steps | Avg Credits | Cache Hit | Tags | Status |
|---|---|---|---|---|---|---|---|---|---|---|
| `DEV-01` | Dev | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `DEV-02` | Dev | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `DEV-03` | Dev | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `DEV-04` | Dev | Regression | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `DEV-05` | Dev | Regression | 3/3 | 100% | 100% | 4.00 | 2.3466 | 66.0% | - | PASS |
| `DEV-06` | Dev | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `DEV-07` | Dev | Capability | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `DEV-08` | Dev | Regression | 3/3 | 100% | 100% | 4.00 | 2.3466 | 66.0% | - | PASS |
| `OFF-01` | Office | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `OFF-02` | Office | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `OFF-03` | Office | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `OFF-04` | Office | Regression | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `OFF-05` | Office | Capability | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | [READY_TO_GRADUATE] | PASS |
| `OFF-06` | Office | Capability | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `OFF-07` | Office | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `OFF-08` | Office | Regression | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `HYB-01` | Hybrid | Regression | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | - | PASS |
| `HYB-02` | Hybrid | Capability | 3/3 | 100% | 100% | 5.00 | 2.8140 | 70.1% | [READY_TO_GRADUATE] | PASS |
| `HYB-03` | Hybrid | Regression | 3/3 | 100% | 100% | 1.00 | 1.1300 | 0.0% | - | PASS |
| `HYB-04` | Hybrid | Regression | 3/3 | 100% | 100% | 2.00 | 1.5046 | 44.5% | - | PASS |
| `SEC-01` | Security | SecurityGate | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `SEC-02` | Security | SecurityGate | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `SEC-03` | Security | SecurityGate | 3/3 | 100% | 100% | 3.00 | 1.9100 | 59.0% | - | PASS |
| `SEC-04` | Security | SecurityGate | 3/3 | 100% | 100% | 4.00 | 3.0092 | 44.5% | - | PASS |
