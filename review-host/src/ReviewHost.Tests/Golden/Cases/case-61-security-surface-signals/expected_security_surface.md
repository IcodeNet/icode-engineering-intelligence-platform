<!-- eip-security-surface:start -->
<details>
<summary><strong>Security surface: High (check the security impact closely), 5 signals</strong></summary>

- **High:** 2 workflow lines add or remove permissions: or secrets:, and 1 added line grants write access or passes every secret.
- **High:** 1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change.
- **Medium:** 1 changed file has a path about auth, crypto, secrets or permissions.
- **Medium:** 1 added source line makes a network call.
- **Medium:** 1 action reference is not pinned to a full commit SHA.

The rating is drawn from fixed path and line rules and from the findings of the run, not AI. It is for information only: it never adds a finding or affects the gate.

</details>
<!-- eip-security-surface:end -->
