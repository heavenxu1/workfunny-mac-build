# Architecture Notes

- `ApiGateway` currently instantiates `QuotaLedger` directly instead of depending on an abstraction.
- `TokenValidator` hardcodes a 30-minute clock skew window regardless of configuration.
- `QuotaLedger` stores balances in an in-memory dictionary without persistence boundaries.