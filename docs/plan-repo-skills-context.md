# Plan: Repo Skills Context (Agent Skills / .agents/skills in EIP)

**Status:** Plan only — not yet scheduled.  
**Roadmap placement:** candidate for a later phase (Context and AI).  


---

## 1. Goal

Include **repo-level agent skills** (e.g. `.agents/skills` and optionally `AGENTS.md` / `.agents/instructions.md`) from the repository under review as **additional context** for the **AI code review plugin**. Repos that already use the [Agent Skills](https://agentskills.io/) format (or Cursor/Copilot-style `.agents/skills`) get AI review that respects their documented conventions and procedures without duplicating rules in EIP policy.

---

## 2. Rationale (current trends)

- **Context-first code review:** Assemble high-signal context (conventions, architecture, procedures) before review. Repo skills are project-specific instructions already maintained for Cursor/Copilot/Claude.
- **Single source of truth:** Conventions live in the repo (e.g. `.agents/skills/*.md`); EIP consumes them instead of asking teams to duplicate rules in `policy.yml` or system prompts.
- **Agent Skills as a standard:** Open format (agentskills.io / Anthropic); widely adopted; Cursor, Copilot, and others already read `.agents/skills`. EIP aligns with that ecosystem.

---

## 3. Scope (plan)

| Item | Description |
|------|-------------|
| **Input** | When running in a repo (`GITHUB_WORKSPACE`), optionally read from the repo: `.agents/skills/**/*.md`; optionally `AGENTS.md` and `.agents/instructions.md`. |
| **Consumer** | **AI review plugin only** — inject content as extra context (e.g. system or user block: “Project conventions and skills: …”). Deterministic plugins (PrRisk, SecretScan, etc.) unchanged unless later extended. |
| **Policy** | New optional section or knobs, e.g. `ai.includeRepoSkills: true` (default configurable), `ai.repoSkillsMaxChars` to cap size. |
| **When absent** | If repo has no `.agents/skills` (or feature disabled), behaviour unchanged; no failure. |

---

## 4. Deliverables (when implemented)

1. **Repo skills loader**  
   - Read from `{GITHUB_WORKSPACE}/.agents/skills/` (all `*.md`); optionally root `AGENTS.md` and `.agents/instructions.md`.  
   - Concatenate with clear section headers; apply `repoSkillsMaxChars` (truncate or skip if over limit).  
   - No read when `ai.includeRepoSkills` is false or path missing.

2. **AI plugin integration**  
   - Pass assembled “repo skills” text into the AI code review plugin’s prompt (e.g. system or user block).  
   - Gate and deterministic plugins unchanged.

3. **Policy**  
   - `ai.includeRepoSkills` (bool, default e.g. `true` when AI enabled).  
   - `ai.repoSkillsMaxChars` (int, default e.g. 20_000–50_000 to control tokens/cost).

4. **Docs & verification**  
   - README and VERIFICATION.md updated with a verification section for this capability.  
   - Unit tests for loader (present/absent, size limit, encoding).

---

## 5. Risks and mitigations

| Risk | Mitigation |
|------|-------------|
| Token/cost | Only include when AI plugin enabled; enforce `repoSkillsMaxChars`; optional topic filter later if needed. |
| Noise / conflict | Treat skills as “follow when applicable”; EIP policy remains source of truth for gate (block vs advisory). |
| Repos without skills | Optional feature; no-op when directory missing or disabled. |
| Format evolution | Rely on stable paths/extension (e.g. `.agents/skills/**/*.md`); document “tested with Agent Skills spec version X”. |

---

## 6. References

- Agent Skills: [agentskills.io](https://agentskills.io/), [specification](https://agentskills.io/specification).
- EIP AI plugin: AICodeReviewPlugin; advisory-only plugins and gate exclusion.
- Related: GitHub Copilot repo instructions, `AGENTS.md` (OpenAI/Cursor), and other portable agent instructions.
- **Related capability:** per-path AI system prompt overrides (`ai.systemPromptOverrides`), for example a React/TypeScript front end and a .NET API in one repository. Skills carry project conventions; prompt overrides carry stack-specific reviewer instructions.

---

## 7. Roadmap placement

- **EIP:** Listed in [roadmap.md](roadmap.md) under "Candidates for later phases".
- **PRD:** Referenced from the roadmap phases in PRD-Consolidated.md.
- **Scheduling:** No implementation until approved and scheduled.
