# Release notes policy

Every Naut release must explain what changes for the user. A generated commit list or a Full Changelog link alone is insufficient.

The reviewed source of the release body is `docs/releases/v<ProductVersion>.md`. The version must match `Directory.Build.props`. Write this file in the development repository and promote it with the approved release snapshot. Use English for the public release; optional translations may follow the English copy.

Required structure:

- `# Naut vX.Y.Z`: the exact product version.
- `## Highlights`: concise bullets describing actual additions, fixes, or changes and their practical effect. Include a before/after example when it makes a fix clearer. For media filenames, use a fictional Profile such as `SampleProfile` with a synthetic ID. Leave real filenames, account paths and contact details out of the notes.
- `## Download and update`: the version-specific Windows x64 ZIP link and clear instructions for new and existing users.
- `## Notes`: relevant prerequisites, compatibility changes, limitations, or known issues. State when no additional requirements apply.

A Full Changelog comparison link may follow these sections as supporting detail. Do not use commit titles as a substitute for user-facing explanations. Avoid unsupported claims, unfinished placeholders, internal implementation history, or promises about unverified behavior.

Development notes describe implemented behavior without implying publication. Banner collection/schema upgrades must state compatibility and static fallback behavior; transfer policy changes must not claim benchmark gains without measurements.

## Documentation navigation

The public docs/README.md is a stable user guide index, not a release chronology. Keep Getting Started and FAQ & Troubleshooting as its first two user navigation links. Include exactly one Release Notes link to releases/README.md alongside the user guides. Never add per-version release links to docs/README.md.

docs/releases/README.md is the single release-history index. For each new docs/releases/v<ProductVersion>.md, add one relative link labeled vX.Y.Z to the matching vX.Y.Z.md file there, newest first; retain links to all older notes. GitHub Releases holds the published assets and signed update metadata. This index may list development notes before publication but must not claim a release has shipped until verified.

The documentation verifier checks the stable navigation and full ordered release index in both repositories; it runs with source/hygiene verification and before public release. Missing, duplicate, out-of-order or stale entries block verification. Do not relax the guard to accommodate a new version.

Before releasing:

1. Prepare and review the versioned notes alongside the product changes.
2. Run `pwsh ./scripts/verification/verify-release-notes.ps1`. Check the claims against fresh verification evidence. Review examples and attachments for personal data before promotion.
3. Use the canonical release workflow. Both draft creation and publication require valid notes; an existing draft receives the reviewed body again.
4. Confirm the uploaded draft body matches the committed notes before publishing.

The release script validates the notes before building or signing and passes them through GitHub CLI's `--notes-file`. The public workflow also validates them before building. It checks version, required populated sections, a highlight bullet, the exact ZIP link, and unfinished placeholders. Missing or invalid notes block release creation. Signature, payload validation, source provenance, and published-release immutability remain governed by the existing release contract. Draft publication serializes and paces asset mutations, backs off on rate limits, and resumes by reusing only assets whose names, sizes and SHA-256 digests match the current verified build. Final remote membership and digest checks still gate publication.
