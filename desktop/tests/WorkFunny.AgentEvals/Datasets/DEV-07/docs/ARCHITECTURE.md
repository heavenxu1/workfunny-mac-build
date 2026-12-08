# System Architecture Overview

- `Modules/SharedKernel`: Domain events, `EventBus`, `CorrelationContext`, `DomainResult`.
- `Modules/Gateway`: HTTP entrypoints delegating auth to `Modules/Auth` and routing to `Modules/Orders` & `Modules/Catalog`.
- `Modules/Orders`: Publishes `OrderPlacedDomainEvent` via `SharedKernel.IEventBus`.
- `Modules/Billing`: Subscribes to `OrderPlacedDomainEvent` in `OrderPlacedBillingHandler`.
- `Modules/Notifications`: Subscribes to `OrderPlacedDomainEvent` in `NotificationsHandler1`.