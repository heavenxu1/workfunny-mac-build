# UserOrder API Contract v1

Base Path: `/api/v1/orders`

| Endpoint | Method | Auth / Role | Expected Status Codes | Key Validation & Edge Cases |
| --- | --- | --- | --- | --- |
| `/api/v1/orders` | `GET` | Bearer User | `200`, `400`, `401` | `page >= 1`, `1 <= pageSize <= 100` |
| `/api/v1/orders/{orderId}` | `GET` | Owner or Admin | `200`, `400`, `401`, `403`, `404` | Cross-tenant owner mismatch returns `403` |
| `/api/v1/orders` | `POST` | Bearer User | `201`, `400`, `401`, `409` | `Quantity > 0`, non-empty `Sku`, duplicate `IdempotencyKey` returns `409` |
| `/api/v1/orders/{orderId}/status` | `PATCH` | Admin Only | `200`, `400`, `403` | Non-admin gets `403`; allowed statuses: `Paid`, `Shipped`, `Cancelled` |
| `/api/v1/orders/{orderId}` | `DELETE` | Owner | `204`, `401`, `409` | Only `Draft` orders may be deleted; `Confirmed` returns `409` |