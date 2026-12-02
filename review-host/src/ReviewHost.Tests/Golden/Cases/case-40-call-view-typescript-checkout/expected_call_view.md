<details>
<summary><strong>Call view of changed code (drawn from the parsed source, not AI)</strong></summary>

Lifelines are the classes and modules of the changed functions and of their direct callers and callees in the changed files. An arrow is a call that resolves by name within the parsed files, in source order within each caller; calls into files that were not parsed are not drawn.

```mermaid
sequenceDiagram
    participant p1_checkout_ts as checkout.ts
    participant p2_pricing_ts as pricing.ts
    participant p3_reservations_ts as reservations.ts
    p1_checkout_ts->>p2_pricing_ts: priceBasket()
    p1_checkout_ts->>p3_reservations_ts: reserveStock()
    p1_checkout_ts->>p1_checkout_ts: sendReceipt()
```

</details>
