<details>
<summary><strong>Call view of changed code (drawn from the parsed source, not AI)</strong></summary>

Lifelines are the classes and modules of the changed functions and of their direct callers and callees in the changed files. An arrow is a call that resolves by name within the parsed files, in source order within each caller; calls into files that were not parsed are not drawn.

```mermaid
sequenceDiagram
    participant p1_OrderService as OrderService
    participant p2_PaymentGateway as PaymentGateway
    p1_OrderService->>p2_PaymentGateway: Capture()
    p2_PaymentGateway->>p2_PaymentGateway: Authorise()
```

</details>
