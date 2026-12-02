<details>
<summary><strong>Call view of changed code (drawn from the parsed source, not AI)</strong></summary>

Lifelines are the classes and modules of the changed functions and of their direct callers and callees in the changed files. An arrow is a call, in source order within each caller, that resolves from what the caller's file declares: its own class or module, an imported symbol or module, or a receiver whose class the file shows (`new`, a typed field, property, parameter or local, or the class name). Other calls, including library calls, constructors and property access, are not drawn.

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
