# Goal: otak-kvm v0.1.13 is merged, installed on this PC and released from a local build (#69, PR #70), as rules.md [release] describes for a month when GitHub Actions starts no job
Workdir: C:\Codes\tsuyoshi-otake\otak-kvm (branch master)

Facts to check against:
- PR #70 head: bc3c0f38e70a215218d1fbd59955f0bed34ad467.
- Merge commit: 495f99b629b861c7326ecef28b6b6e514113446d.
- The MSI is `build/installer/output/otak-kvm-0.1.13.msi`, and its checksum file is `build/installer/output/otak-kvm-0.1.13.msi.sha256`.

How to check:
- Git Bash runs `git` and `gh`.
- Windows PowerShell (`powershell -NoProfile -Command '...'`) reads hashes, the registry, services and processes. Put a script in a file when the quoting gets hard.

## Criteria
- C1: PR #70 is squash-merged, and the merge has exactly the PR head's tree.
  - Verify: `gh pr view 70 --json state,mergeCommit,headRefOid`; `git rev-parse 495f99b^{tree} bc3c0f3^{tree}`; `git rev-list --parents -n1 495f99b`; `gh issue view 69 --json state`; `git ls-remote origin refs/heads/master`.
  - Expect:
    - state MERGED, mergeCommit 495f99b…;
    - the two trees are equal;
    - 495f99b has one parent (a squash);
    - Issue #69 is CLOSED;
    - origin's master is 495f99b or a descendant of it.
- C2: v0.1.13 is an annotated tag on the merge commit, and origin has it.
  - Verify: `git cat-file -t v0.1.13`; `git rev-parse v0.1.13^{commit}`; `git ls-remote --tags origin 'refs/tags/v0.1.13*'`.
  - Expect:
    - the type is `tag`;
    - it points to 495f99b…;
    - origin lists `refs/tags/v0.1.13`, and its peeled `^{}` entry is 495f99b….
- C3: The GitHub release carries this MSI.
  - Verify:
    - `gh release view v0.1.13 --json name,isDraft,isPrerelease,assets`;
    - `gh release list --limit 1`;
    - `Get-FileHash -Algorithm SHA256` of the local MSI and of the local .sha256 file;
    - the .sha256 file's content and byte size.
  - Expect:
    - name `otak-kvm v0.1.13`, not a draft or a prerelease, and the release listed as Latest;
    - exactly two assets, `otak-kvm-0.1.13.msi` and `otak-kvm-0.1.13.msi.sha256`;
    - the MSI asset's `digest` is `sha256:` plus the local MSI's hash, lowercase;
    - the .sha256 file reads `<that hash>  otak-kvm-0.1.13.msi` (two spaces) and is 87 bytes;
    - the .sha256 asset's digest is the local .sha256 file's hash.
- C4: The release notes are the `## v0.1.13` section of docs/RELEASES.md at the tag.
  - Verify: `gh release view v0.1.13 --json body`; `git show v0.1.13:docs/RELEASES.md`. Compare the non-empty lines (trimmed) between the `## v0.1.13` heading and the next `## ` heading.
  - Expect: the same lines in the same order.
  - Also expect the section to say that the app and the Service are the same code as v0.1.12. `git diff --stat v0.1.12 v0.1.13 -- src tests build global.json Directory.Build.props Directory.Packages.props` shows no change.
- C5: The release was made by hand, not by a workflow.
  - Verify:
    - `gh api repos/tsuyoshi-otake/otak-kvm/releases/tags/v0.1.13 --jq '.author.login, [.assets[].uploader.login]'`;
    - `gh run list --commit 495f99b629b861c7326ecef28b6b6e514113446d --json databaseId,workflowName,event,headBranch,conclusion`;
    - `gh run view <id> --json jobs` for each CI or Release run listed.
  - Expect:
    - the release author and both uploaders are `tsuyoshi-otake`;
    - no run of the CI workflow for 495f99b (a push to master starts no CI, #69);
    - every Release run for 495f99b has headBranch `v0.1.13`, and its job ran 0 steps;
    - runs of `Dependabot Updates` are allowed.
- C6: This PC runs the installed 0.1.13.
  - Verify:
    - the Uninstall registry entries (`HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*`) whose DisplayName is `otak-kvm`;
    - `Get-Service otak-kvm`;
    - the ProductVersion of `C:\Program Files\otak-kvm\Service\OtakKvm.Service.exe` and `C:\Program Files\otak-kvm\App\otak-kvm.exe`;
    - `Get-Process -Name otak-kvm`.
  - Expect:
    - exactly one otak-kvm entry, with DisplayVersion 0.1.13;
    - the service is Running;
    - both files are `0.1.13+495f99b629b861c7326ecef28b6b6e514113446d`;
    - exactly one otak-kvm process, whose Path is the App exe above.
- C7: The checkout is clean and the PR branch is gone.
  - Verify: `git branch --show-current`; `git rev-parse HEAD origin/master`; `git branch --list 'fix/69*'`; `git ls-remote --heads origin 'fix/69*'`; `git status --porcelain --untracked-files=no`.
  - Expect:
    - the current branch is master;
    - HEAD equals origin/master;
    - no local or remote `fix/69` branch;
    - no modified tracked file.

## Out of scope (reported, not graded)
- A real CI or Release run on GitHub: the account's Actions minutes are used up until November.
