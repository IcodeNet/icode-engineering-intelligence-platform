<!-- eip-security-surface:start -->
<details>
<summary><strong>Security surface: High (check the security impact closely), 5 signals</strong></summary>

- **High:** 2 workflow lines add or remove `permissions:`, `secrets:` or `pull_request_target`, and 1 added line grants write access, passes every secret or adds the `pull_request_target` trigger.
- **High:** 1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change.
- **Medium:** 1 changed file has a path about auth, crypto, secrets or permissions.
- **Medium:** 1 added source line makes a network call.
- **Medium:** 1 action reference is not pinned to a full commit SHA.

The rating is drawn from fixed path and line rules and from the findings of the run, not AI. It is for information only: it never adds a finding or affects the gate.

</details>

**Callers and operators:** 1 change (1 changed public interface or signature). AI reading: not checked (AI review is off).
<!-- eip-security-surface:end -->
