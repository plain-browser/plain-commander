# Podpis i wydanie pakietu z GitHuba

Wypchnięcie tagu `vX.Y.Z` uruchamia `.github/workflows/release.yml` i bez żadnego ręcznego kroku powstaje wydanie na
GitHubie: testy → pakiety x64 i ARM64 → podpis DRAFTWAY sp. z o.o. (Azure Artifact Signing) → wydanie z opisem
z `docs/release-notes-X.Y.Z.md`. Ten sam tag uruchamia `store.yml`; pakiet ze Sklepu podpisuje Microsoft i ma własną
tożsamość, tutejszy podpis go nie dotyczy.

## Jednorazowa konfiguracja

**Azure** (konto `draftway-signing`, profil `draftway-public`, te same co w pomoc.draftway.pl):

1. Microsoft Entra ID → App registrations → New registration, nazwa `ci-plain-commander`, bez adresu przekierowania.
   Osobna rejestracja, żeby publiczne repozytorium nie miało nic wspólnego z dostępami innych projektów.
2. W tej rejestracji: Certificates & secrets → Federated credentials → Add credential → **Other issuer**:
   - Issuer: `https://token.actions.githubusercontent.com`
   - Subject identifier: `repo:plain-browser@347736055/plain-commander@1447040198:environment:release`
   - Audience: `api://AzureADTokenExchange`

   Nie wybierać gotowego scenariusza „GitHub Actions”, jeśli nie pozwala wpisać tego podmiotu: repozytorium używa
   podmiotów z numerami (`use_immutable_subject`), więc zwykłe `repo:plain-browser/plain-commander:…` nie zadziała.
3. Konto `draftway-signing` → Certificate profiles → `draftway-public` → Access control (IAM) → Add role assignment:
   rola **Artifact Signing Certificate Profile Signer**, członek `ci-plain-commander`. Tylko na profilu, nie na
   subskrypcji.

**GitHub**, środowisko `release` (założone 2026-12-22, dopuszcza tylko gałąź `main` i tagi `v*`; zmienna `SIGNING_ENDPOINT`
ustawiona). Brakujące sekrety środowiska:

```bash
gh secret set AZURE_CLIENT_ID --env release --repo plain-browser/plain-commander
gh secret set AZURE_TENANT_ID --env release --repo plain-browser/plain-commander
gh secret set AZURE_SUBSCRIPTION_ID --env release --repo plain-browser/plain-commander
```

`AZURE_CLIENT_ID` to „Application (client) ID” nowej rejestracji; dwa pozostałe są takie same jak w repozytorium
pomocy zdalnej. Hasła ani klucza nie ma nigdzie.

**Próba bez wydawania:** Actions → release → Run workflow na `main`. Podpisane pakiety są w artefakcie `signed`.

## Wydanie wersji

1. Wersja w `Directory.Build.props` i `src/PlainCommander.App/Package.appxmanifest`, opis w
   `docs/release-notes-X.Y.Z.md` (po angielsku), tekst dla Sklepu w `docs/store/whats-new-en.txt`.
2. Commit na `main`, zielone CI, tag `vX.Y.Z`. Resztę robi workflow. Zgłoszenie do Sklepu nadal czeka na zatwierdzenie.

Plików w wydaniu nie nazywa się wersją (`PlainCommander-x64.msix`), więc strony nie trzeba przy wydaniu zmieniać.

## Co warto wiedzieć

- **Wydawca** w pakiecie (`build/github-identity.json`) musi być co do znaku równy podmiotowi certyfikatu. Zmiana danych firmy
  w certyfikacie oznacza nową tożsamość pakietu, czyli dla Windows inną aplikację.
- **Przejście z 1.18:** stary pakiet miał wydawcę `CN=PlainCommander`. Nowy przy pierwszym uruchomieniu przejmuje jego
  ustawienia (`SettingsStore.TakeOver`); starego trzeba potem odinstalować ręcznie.
- **Bez zatwierdzania:** kto może wypchnąć na `main` i dodać tag `v*`, ten podpisuje nazwą firmy, a tę samą nazwę sprawdza
  przy aktualizacji agent pomocy zdalnej. Podpisuje tylko zadanie `sign`, które nie uruchamia kodu z repozytorium.
  Żeby wrócić do zatwierdzania, wystarczy dodać recenzenta w środowisku `release`.
- Certyfikat żyje kilka dni, dlatego podpis ma znacznik czasu, a workflow go sprawdza.
- `build/msix.ps1` nadal buduje pakiet z certyfikatem deweloperskim, tylko do własnego użytku.
