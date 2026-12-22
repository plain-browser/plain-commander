# Budowanie wydania

| Skrypt | Co robi |
|---|---|
| `make-icons.ps1` | rysuje ikonę (dwa panele na akcentowym kwadracie) we wszystkich rozmiarach do `src/PlainCommander.App/Assets` oraz `PlainCommander.ico` dla exe |
| `msix.ps1 [-Platform x64]` | buduje podpisany pakiet MSIX do `build/out/`; przy pierwszym użyciu tworzy samopodpisany certyfikat deweloperski `dev-cert.pfx` / `dev-cert.cer` (ignorowane przez git) |
| `msix-github.ps1` | buduje niepodpisane pakiety x64 i ARM64 do wydania na GitHubie; podpisuje je `release.yml` (zob. `docs/podpis-github.md`) |
| `install-dev.ps1` | instaluje pakiet lokalnie; zaufanie certyfikatowi deweloperskiemu wymaga jednorazowo podniesionej powłoki |

Pętla deweloperska nadal buduje wersję niepakowaną (`dotnet build`), MSIX powstaje tylko z `-p:Packaged=true`.
Certyfikat deweloperski służy tylko do własnego użytku; wydania podpisuje workflow.

Uwaga: `build/out/` i certyfikat deweloperski (`dev-cert.pfx`) nie są w repozytorium; `msix.ps1` tworzy je od nowa, jeśli ich brakuje.
