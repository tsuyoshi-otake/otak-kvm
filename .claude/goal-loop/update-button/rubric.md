# Update from inside the app with a button (#86)

Goal: the tray finds a newer release by itself; nothing is downloaded or
installed until the user presses the button; what is installed is the file the
release describes. Never start msiexec, stop the installed otak-kvm or press
the button against the real installer to check this.

- C1 Only a newer stable release of this repository counts.
  Verify: read src/OtakKvm.App/Updates/LatestRelease.cs and run
  `OtakKvm.App.Tests.exe -class OtakKvm.App.Tests.Updates.LatestReleaseTests`.
  Expect: vX.Y.Z compared by number, exactly one otak-kvm-X.Y.Z.msi, URL of
  that tag, size 1..200 MB, a sha256 digest; anything else is refused.
- C2 The file that was checked is the file that is installed.
  Verify: read GitHubReleases.DownloadAsync and AppUpdater.InstallAsync, run
  GitHubReleasesTests. Expect: size and SHA-256 checked on the handle that
  stays open without write or delete sharing until msiexec ended; no file is
  left after a failure.
- C3 No install without the button.
  Verify: callers of InstallCommand / MsiInstaller.InstallAsync in src.
  Expect: only the About page's button and the tray item; OnPoll only checks.
- C4 Checks are bounded.
  Verify: read UpdateSchedule and AppUpdater.LookForUpdateAsync, run
  UpdateScheduleTests. Expect: one at a time, hourly with jitter, growing
  delays after failures, GitHub's wait kept (6 h at most) for clicks too.
- C5 Every operation ends in Idle with a text that says how it went; an
  automatic check that fails is silent and logged once per outage.
  Verify: read AppUpdater, run AppUpdaterTests. Expect: as stated.
- C6 The install keeps AUTOSTART=0, never restarts Windows, and the tray does
  not replace itself before the installer ended.
  Verify: read MsiInstaller and TrayHost.RelaunchIfUpdated, run
  MsiInstallerTests. Expect: as stated.
- C7 Nothing about the user leaves the PC and no path is logged.
  Verify: the request headers in GitHubReleases, the AppErrorLog calls.
  Expect: User-Agent "otak-kvm" only, no token.
- C8 Nothing else broke.
  Verify: `dotnet build` and all test projects. Expect: 0 warnings, 0 failed.
- C9 README, docs/DESIGN.md section 12 and CLAUDE.md say the same as the code.
