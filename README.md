# otak-kvm

A modern software KVM for Windows with backward compatibility for Microsoft
Mouse Without Borders. Share one keyboard and mouse across multiple Windows
machines, including legacy Windows XP SP3 hosts still running classic MWB.

## Status

Pre-alpha. Scaffolding only. See [docs/DESIGN.md](docs/DESIGN.md) for the full
technical design.

## Key goals

- **Robust reconnection** via QUIC + mDNS (fixes MWB's long-standing fragility
  around sleep/resume, NIC changes, and Wi-Fi roaming).
- **Legacy interop** with Mouse Without Borders 1.x/2.x by speaking the same
  wire format (unchanged since 2008).
- **Mixed mesh**: an otak-kvm host can simultaneously speak native QUIC to
  other otak-kvm peers and MWB TCP to XP/MWB peers, bridging both worlds.
- **One MSI per release**: the Service and the tray app ship together in
  one per-machine MSI built by `release.yml`; updating means installing
  the newer MSI over the old one, so the two never drift apart.

## Requirements

- Windows 10 21H2 or later (x64 / ARM64)
- .NET 10 SDK 10.0.303 or a later 10.0.3xx patch for building (`global.json`)
- Administrative privilege to install the Windows Service
- The physical console session. Input is captured and injected in the
  session at the console only; Remote Desktop sessions are not
  supported, and input on the lock screen or a UAC prompt is not
  followed (key state is reset when such a screen appears).
- Optional, to receive Ctrl+Alt+Delete from another PC: the
  `SoftwareSASGeneration` policy ("Disable or enable software Secure
  Attention Sequence" under Computer Configuration > Administrative
  Templates > Windows Components > Windows Logon Options) set to
  *Services* or *Services and Ease of Access applications*. The installer
  does not change it; without it the keys arrive as ordinary input and no
  secure desktop appears (event 2012 in the diagnostics log says so).

## Install

Run the release MSI as an administrator. The machine needs the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
(x64); without it the MSI says so and stops before it changes anything:

```
msiexec /i otak-kvm-X.Y.Z.msi
```

- The tray app starts at every sign-in, icon only. `AUTOSTART=0` leaves
  that out; the MSI does not remember it, so pass it with every update.
- To update, press the update button in the tray menu or on the
  "バージョン情報" page. The tray looks for a new release on GitHub at
  the start and about once an hour (this can be turned off on that page);
  nothing is downloaded or installed before the button is pressed, and
  Windows asks for administrator approval once. Installing the newer MSI
  over the old one by hand works too. No reboot is needed.
- Uninstalling removes `%ProgramData%\otak-kvm` (settings, pairing keys,
  logs). `msiexec /x otak-kvm-X.Y.Z.msi KEEPDATA=1` keeps it.

See [docs/DESIGN.md](docs/DESIGN.md) section 12 for the details.

## Layout

```
src/        Production projects (Core, Transport, Service, App, ...)
tests/      Unit tests
docs/       Design docs and protocol notes
build/      Installer packaging
samples/    Interop harnesses for testing against real MWB
```

## License

MIT. Portions derived from Microsoft Mouse Without Borders (MIT).
