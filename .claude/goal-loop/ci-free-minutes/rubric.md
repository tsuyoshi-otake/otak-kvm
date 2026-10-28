# Goal: otak-kvm's GitHub Actions fits in GitHub Free (#69): CI runs once per ready PR, never on a push to master, a draft, or a docs/memory-only change; Release PR builds follow the same gates; Dependabot proposes monthly grouped PRs; the process is written down
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch fix/69-ci-free-minutes, from master 6a29e70)

GitHub Actions cannot run for this account this month (the included minutes are used up), so every check is static.
- Parse YAML with the task venv: `~/tmp/otak-kvm-69-venv/Scripts/python.exe -c "import sys, yaml; print(yaml.safe_load(open(sys.argv[1], encoding='utf-8')))" <file>`. PyYAML reads the key `on` as the boolean `True`.
- GitHub path filters: `*` matches within one path segment (never `/`), `**` matches across segments, and a pattern without `/` such as `*.md` matches at the repository root only.

## Criteria
- C1: ci.yml runs only for pull requests to master/main and by hand. Verify: parse `.github/workflows/ci.yml`. Expect:
  - the trigger keys are exactly `pull_request` and `workflow_dispatch` (no `push`);
  - `pull_request.branches` is [master, main];
  - `pull_request.types` is [opened, synchronize, reopened, ready_for_review].
- C2: Drafts and superseded runs cost nothing. Verify: parse ci.yml and `.github/workflows/release.yml`. Expect:
  - in both, every job has `if: ${{ !github.event.pull_request.draft }}`, which is true for `workflow_dispatch` and tag pushes, where `github.event.pull_request` is absent;
  - both have a top-level `concurrency` whose group contains `github.event.pull_request.number || github.ref`;
  - ci.yml's `cancel-in-progress` is `true`;
  - release.yml's is `${{ github.event_name == 'pull_request' }}`, so a tag run is never cancelled;
  - every job's `timeout-minutes` is 15;
  - release.yml's `pull_request.types` is [opened, synchronize, reopened, ready_for_review].
- C3: Docs- and memory-only PRs skip CI, but never a file a test reads. Verify: parse ci.yml's `pull_request.paths-ignore`, and list what the tests read from the repository: `rg -n -A3 "RepositoryRoot\(\)" tests`. Expect:
  - paths-ignore is exactly {`.claude/**`, `*.md`, `docs/DESIGN.md`, `docs/PROTOCOL-LEGACY.md`, `docs/RELEASES.md`, `docs/VERIFICATION.md`, `specs/**`, `LICENSE`, `.github/dependabot.yml`};
  - under the glob rules above, no pattern matches a file the tests read: `docs/LOGGING.md`, `build/installer/Product.wxs`, `build/installer/install-service.ps1`, `src/OtakKvm.App/**/*.xaml`;
  - no pattern matches anything under `src/`, `tests/`, `build/`, `.github/workflows/` or `samples/`, nor `global.json`, `Directory.Build.props`, `Directory.Packages.props` or `otak-kvm.sln`.
- C4: What CI and the release do is unchanged. Verify: `git diff master -- .github/workflows/ci.yml .github/workflows/release.yml`. Expect:
  - no change to `permissions`, `runs-on`, any `uses:` SHA, any step's `run` or `with`, the tag pattern `v*.*.*`, or release.yml's PR `paths` (`.github/workflows/release.yml`, `build/installer/**`);
  - the diff touches only comments, the `on` block (types, paths-ignore, ci.yml's removed push trigger), `concurrency`, job `if`, and `timeout-minutes`.
- C5: Dependabot opens at most one PR per ecosystem a month. Verify: parse `.github/dependabot.yml`. Expect:
  - three updates (nuget, github-actions, dotnet-sdk), each with `schedule.interval: monthly` and `cooldown.default-days: 3`;
  - nuget and github-actions each have one group whose `patterns` is ["*"].
- C6: The process is written where the next session reads it. Verify: `rg -n "#69" CLAUDE.md docs/DESIGN.md docs/RELEASES.md .claude/memory/rules.md`, and read those lines. Expect:
  - CLAUDE.md says:
    - open a PR as a draft, push everything (memory notes included), and `gh pr ready` after the local verification;
    - a push to master runs no CI, and `gh workflow run` starts a run by hand;
    - when another PR merged since a PR's last run, `gh pr update-branch` before merging it;
    - when Actions starts no job, run the ci.yml steps locally and build the release locally (rules.md [release]).
  - DESIGN.md §12 says Dependabot proposes monthly, grouped per ecosystem, and has a bullet on the CI budget (GitHub Free, 2,000 minutes a month shared by the account's private repositories).
  - RELEASES.md's header mentions the local release.
  - rules.md:
    - no longer tells anyone to fix Billing & plans;
    - its [release] rule about reading the PR's CI result refers to ready PRs;
    - its [ci] rule no longer tells anyone to read a master CI run after a merge.
- C7: Only the intended files changed. Verify: `git status --porcelain --untracked-files=all -- . ':!.claude/goal-loop/audit-issues' ':!.claude/goal-loop/easy-mouse-setting' ':!.claude/goal-loop/tray-relaunch' ':!.dotnet-cli' ':!grep.exe.stackdump'`, then `git diff --stat master`. Expect: changes only in:
  - `.github/workflows/ci.yml`, `.github/workflows/release.yml` and `.github/dependabot.yml`;
  - `CLAUDE.md`, `docs/DESIGN.md` and `docs/RELEASES.md`;
  - `.claude/memory/rules.md` and `.claude/memory/journal.md`;
  - `.claude/goal-loop/ci-free-minutes/rubric.md`.

## Out of scope (reported, not graded)
- A real run on GitHub: it needs next month's minutes.
- The other repositories of the account (tkw, jev-cli, disk-manage, ax-rs, battery-monitor).
