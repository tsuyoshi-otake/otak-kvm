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
- **Self-updating** via Velopack, so the distribution does not go stale.

## Requirements

- Windows 10 21H2 or later (x64 / ARM64)
- .NET 10 SDK (RC1 or later) for building
- Administrative privilege to install the Windows Service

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
