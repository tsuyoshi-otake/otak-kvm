# Installer: missing .NET 10 Desktop Runtime (#79)

Goal: the MSI says that the runtime is missing, with a download link, before
it copies a file or removes the old version, and never stops an uninstall.
Never install, upgrade or remove the machine's own otak-kvm to check this.

- C1 The rules are in the package.
  Verify: read build/installer/Product.wxs. Expect: DotNetCompatibilityCheck
  desktop / x64 / 10.0.0 / minor; Launch condition `Installed OR <property>="0"`;
  the message names ".NET 10 Desktop Runtime (x64)" and the download address;
  the extension's action overridden with `NOT Installed` in both sequences.
- C2 The rules are tested and tied to the App's target framework.
  Verify: `dotnet test tests/OtakKvm.Service.Tests --filter "FullyQualifiedName~InstallerContract"`.
  Expect: all pass, and the test takes the version from OtakKvm.App.csproj.
- C3 The version is what the published App asks for.
  Verify: `*.runtimeconfig.json` of a build of src/OtakKvm.App and
  src/OtakKvm.Service. Expect: no framework above 10.0.0, only
  Microsoft.NETCore.App and Microsoft.WindowsDesktop.App.
- C4 Local and tag builds use the same pinned extension.
  Verify: build-msi.ps1 and .github/workflows/release.yml.
  Expect: WixToolset.NetFx.wixext/5.0.2 in both.
- C5 Without the runtime the MSI stops first; with it the check passes.
  Verify: the logs of the runs named in the brief.
  Expect: value 12290, the message, 1603 and no InstallInitialize /
  RemoveExistingProducts / InstallFiles without it; value 0 with it.
- C6 A name with several addresses means the connected machine (#78).
  Verify: `--filter "FullyQualifiedName~FileUpload"` and read
  FileUploadHandler.ResolveKnownTargetAsync. Expect: pass; an unknown
  address is still refused.
- C7 Nothing else broke.
  Verify: `dotnet build` and all test projects. Expect: 0 warnings, 0 failed.
- C8 README, docs/DESIGN.md §12 and CLAUDE.md say the same as the package.
