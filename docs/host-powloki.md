# Rozszerzenia powłoki w osobnym procesie — plan

Stan: etapy 1–4 scommitowane (07993f3, 8bd6177, f74a78c), etap 5: wydane jako 1.17.0 2026-12-19. Pomysł z Arke (jego `--shell-host`); kod piszemy sami,
bo Arke ma licencję AGPL, a my MPL-2.0.

## 1. Po co

Menu kontekstowe Windows (prawy klik, Shift+F10) ładuje do procesu **cudze biblioteki**: 7-Zip, antywirusy,
Dropbox, wtyczki do edytorów, „Udostępnij”, „Wyślij do”. Gdy jedna z nich się zawiesi albo padnie, pada cały
Plain Commander. Dziś robi to `ShellContextMenu.Show` w procesie aplikacji, na wątku interfejsu, więc wisząca
wtyczka zamraża okno (`TrackPopupMenuEx` czeka na `QueryContextMenu`).

Cel: **żadna biblioteka spoza naszego pakietu nie jest ładowana do procesu aplikacji przy pracy z menu**. Awaria
albo zawieszenie wtyczki kończy się komunikatem i restartem pomocnika, a program działa dalej.

## 2. Co dziś ładuje cudzy kod do procesu aplikacji

| Miejsce | Co się ładuje | Zagrożenie | W planie |
|---|---|---|---|
| `ShellContextMenu` (menu prawego przycisku) | `IContextMenu` handlery z rejestru | duże: zawieszenia i awarie | **etap 1–2** |
| `NativeIcons` (`SHGetFileInfo` dla .exe, .lnk, .ico, folderów) | handlery ikon i nakładek | średnie | etap 3 |
| `WindowsFileDetails` (`SHGetPropertyStoreFromParsingName`) | handlery właściwości (kodeki, pakiety biurowe) | średnie, wołane z 8 wątków | etap 3 |
| `ShellLauncher` (Enter na pliku), `RecycleBin` (`IFileOperation`) | handlery czasowników, `ICopyHook` | małe, zawieszenie już naprawione w 1.16.5 | etap 4, opcjonalnie |
| Podgląd obrazów (WIC), sieć (`WNet*`), okna wyboru plików | kodeki, dostawcy sieci | małe | poza planem |

## 3. Decyzja projektowa: gdzie rysujemy menu

**Opcja A (zalecana): pomocnik pokazuje prawdziwe menu Windows.** Pomocnik ma własne niewidoczne okno, buduje
`IContextMenu`, pokazuje `TrackPopupMenuEx` w podanym punkcie ekranu i wywołuje wybrane polecenie. Aplikacja
tylko prosi o menu i czeka na wynik. Wygląd, podmenu „Wyślij do” i „Otwórz za pomocą”, pozycje rysowane przez
rozszerzenia (`WM_DRAWITEM`) i skróty literowe zostają takie jak dziś, bo to to samo menu.

**Opcja B: odczytać menu do danych i narysować własnym WinUI** (tak robi Arke: własne szybkie menu plus „More
options”). Daje zgodny z aplikacją wygląd i brak czekania na pierwsze menu, ale to kilkukrotnie większa praca
(ikony pozycji, podmenu wypełniane przy otwarciu, pozycje rysowane przez rozszerzenia, dostępność). Nie teraz.

Dalej plan opisuje opcję A.

## 4. Architektura

- **Ten sam exe.** `PlainCommander.exe --shell-host <pid aplikacji>`, dokładnie jak istniejący `--elevated` w
  `Program.Main`: przed utworzeniem XAML, więc start to czas uruchomienia .NET, nie WinUI. W pakiecie MSIX proces
  potomny dziedziczy tożsamość pakietu.
- **Komunikacja.** Zwykłe prawa, więc przekierowane stdin/stdout, po jednym komunikacie JSON w wierszu
  (ten sam układ co `ElevationChannel`; potok nazwany nie jest potrzebny, bo nie ma podnoszenia uprawnień).
  Typy komunikatów i klient w `Core` (testowalne bez Windows), implementacja pomocnika w `App` (CsWin32).
- **Klient** (`ShellHostClient`, `Core`): uruchamia pomocnika leniwie, serializuje żądania, **nigdy nie blokuje
  wątku interfejsu** (`Task`), pilnuje limitów czasu, zabija i restartuje pomocnika.
- **Pomocnik** (`ShellHost`, `App`): wątek STA z pętlą komunikatów, niewidoczne okno-właściciel menu (PerMonitorV2
  z manifestu), `IContextMenu/2/3` jak dziś w `ShellContextMenu`, tylko wywołane z okna pomocnika.
- **Przejęcie pierwszego planu.** Aplikacja woła `AllowSetForegroundWindow(pid pomocnika)` tuż przed prośbą, a
  pomocnik `SetForegroundWindow` na swoim oknie przed `TrackPopupMenuEx`; bez tego menu nie dostaje fokusu i nie
  zamyka się kliknięciem obok.
- **Okna poleceń** (Właściwości, dialogi 7-Zip) dostają jako rodzica okno aplikacji (`hwnd` w
  `CMINVOKECOMMANDINFOEX`), żeby pojawiały się nad nią. Sprawdzić na VM; jeśli nie działa między procesami,
  zostaną niezależnymi oknami (do zaakceptowania).
- **Czas życia.** Pomocnik startuje przy pierwszym menu i czeka na następne. Po poleceniu, które mogło otworzyć okna
  lub użyć schowka (Kopiuj, Wytnij, Właściwości), **nie kończy się od razu**: wywołuje `OleFlushClipboard` i
  zamyka się, gdy jego okna znikną; kolejne menu obsługuje nowy pomocnik. Wymiana co kilkaset menu (niektóre
  rozszerzenia zostawiają wątki).
- **Nasza strona przy błędach:** pomocnik ginie (EOF) → komunikat w stopce „Menu systemowe nie odpowiedziało”, log,
  następny prawy klik startuje nowy. Brak odpowiedzi w limicie → zabicie procesu, to samo.
- **Diagnostyka.** Przy zabiciu zapisujemy do logu **które moduły pomocnik załadował od startu** (różnica z listą
  modułów po starcie), więc widać winną wtyczkę. Tego Arke nie ma.
- **Wyłącznik awaryjny.** Klucz `shellHost` w `settings.json` (domyślnie `true`, bez interfejsu i tłumaczeń):
  `false` wraca do menu w procesie aplikacji na jedno wydanie, na wypadek problemu u kogoś.

## 5. Etapy

**Etap 1 — pomocnik i menu (ok. 2 dni).** Protokół i `ShellHostClient` w Core, `--shell-host` w `Program.Main`,
`ShellHost` w App z przeniesionym kodem `ShellContextMenu`, `MainWindow.ShowShellMenu` woła klienta
asynchronicznie. Zachowanie menu bez zmian. Testy jednostkowe klienta z udawanym pomocnikiem: kolejkowanie,
limit czasu → zabicie i restart, EOF, drugie żądanie w trakcie pierwszego, anulowanie przy zamykaniu aplikacji.

**Etap 2 — odporność i dowody (ok. 1–2 dni).** Rozszerzenie testowe jako serwer COM na `comhost` (.NET), rejestrowane
w `HKCU\Software\Classes\*\shellex\ContextMenuHandlers`, które na komendę (nazwa pliku) wisi, rzuca wyjątek albo
robi `Environment.FailFast` w `QueryContextMenu`. Sprawdzenia na VM:
1. menu takie samo jak przed zmianą (Wyślij do, Otwórz za pomocą, rysowane pozycje), mysz i Shift+F10/klawisz menu,
   wielokrotne zaznaczenie, skala 150%;
2. wisząca wtyczka: okno aplikacji działa, po limicie komunikat, kolejne menu działa;
3. `taskkill` pomocnika w trakcie menu i w trakcie polecenia: aplikacja żyje;
4. Kopiuj z menu i Wklej w aplikacji po zamknięciu pomocnika;
5. Właściwości i dialogi nad oknem aplikacji;
6. zainstalowany MSIX (tożsamość pakietu), nie tylko build deweloperski.

**Etap 3 — ikony i właściwości (ok. 2 dni).** Ikony plików z własną ikoną (.exe, .lnk, .ico…) i właściwości
(sortowanie po kolumnie szczegółów) przez pomocnika, **partiami** (np. 200 plików na komunikat), z pamięcią
podręczną po naszej stronie. Przed zmianą zmierzyć na `C:\perf\100k` i w folderze z dużą liczbą .exe: czas pierwszego
wyświetlenia i sortowania po szczegółach. Jeśli koszt rozmowy z procesem jest zauważalny, ten etap odpada albo
dostaje własny próg (np. pomocnik tylko dla plików spoza `System32`).

**Etap 4 — opcjonalnie.** Enter na pliku (`ShellExecute`) i kosz przez powłokę w pomocniku. Decyzja po etapach
1–3, jeśli ktoś zgłosi realny problem; dziś zawieszenie interfejsu jest już usunięte.

**Etap 5 — wydanie.** Opis w README i `docs/`, notatki wydania, przegląd logów po testach, wydanie jako 1.17.0
(zmiana architektury, nie poprawka).

## 6. Ryzyka

- **Fokus i okna.** Najczęstsze kłopoty u takich pomocników: menu bez fokusu, dialog za oknem aplikacji. Stąd
  najwięcej testów w etapie 2.
- **Pierwsze menu po starcie jest wolne** (ładowanie rozszerzeń; Arke mierzył 2,5–9 s na PC dewelopera). Łagodzenie:
  start pomocnika w tle zaraz po pokazaniu okna (niski priorytet), kursor oczekiwania. Rozgrzewanie „zapasowego”
  pomocnika jak u Arke dopiero, gdy pomiary pokażą potrzebę.
- **Schowek i drag-and-drop z menu** należą do procesu, który je utworzył: stąd odroczone zamykanie pomocnika.
- **Pomocnik jako cel dla antywirusa:** to ten sam podpisany exe; bez nowych plików w pakiecie.
- **Rozszerzenia 32-bitowe:** nie ładują się do procesu 64-bitowego ani dziś, ani po zmianie (bez regresji).
- **Wersja ze Sklepu:** ten sam mechanizm, bez dodatkowych uprawnień; potwierdzić na pakiecie Sklepu.

## 7. Czego to nie załatwia

Podglądu obrazów i miniatur (kodeki WIC ładowane przez WinUI), dostawców sieciowych (`WNet*`), okien wyboru plików
i samego WinUI. Dalej w procesie aplikacji zostają też jej własne biblioteki.

## 8. Do rozstrzygnięcia przed startem

1. Opcja A (prawdziwe menu Windows w pomocniku) czy B (własne menu)? **Zalecenie: A.**
2. Wyłącznik `shellHost` tylko w `settings.json`, bez interfejsu? **Zalecenie: tak.**
3. Etap 3 (ikony i właściwości) w tym samym wydaniu co menu, czy po pomiarach osobno? **Zalecenie: osobno.**

## 9. Etap 1 — co jest zrobione i co sprawdzone

Kod: `Core/ShellHost/` (protokół, `ShellHostServer`, `ShellHostClient`), `App/Services/ShellHost.cs` (okno-właściciel,
pętla komunikatów, `--shell-host` w `Program.Main`), `ShellContextMenu.Show` z hakami, `MainWindow.ShowShellMenu`
asynchronicznie, wyłącznik `shellHost` w `settings.json`. Testy: 14 w `ShellHostTests` (klient z prawdziwym serwerem
na kanałach w pamięci). Limit na pokazanie menu: 20 s.

Sprawdzone ręcznie na VM (Debug, nie MSIX): menu wygląda tak samo, mysz i Esc, kliknięcie obok zamyka menu, pomocnik
jest używany ponownie po menu bez polecenia, Właściwości otwierają się (okno w procesie pomocnika, pomocnik czeka i
zamyka się po jego zamknięciu), Kopiuj z menu zostaje w schowku po wyjściu pomocnika (`files: …\build`), „Wklej”
pojawia się w następnym menu, zabicie pomocnika przy otwartym menu daje komunikat w stopce i następne menu działa na
nowym pomocniku, zamknięcie aplikacji z otwartym menu nie zostawia procesów.

## 10. Etap 2 — odporność (2026-12-18)

Rozszerzenie testowe: klasa COM w .NET (`comhost`), rejestrowana w `HKCU\Software\Classes` dla plików i folderów,
zachowanie z pliku trybu (`ok`, `hang`, `throw`, `failfast`). Leży poza repozytorium (katalog roboczy sesji), na VM
zostało usunięte z rejestru.

| Sytuacja | Wynik na VM |
|---|---|
| `ok` | pozycja „PcExt test item” w menu, wczytana w pomocniku, nie w aplikacji |
| `hang` | okno aplikacji reaguje przez cały czas, po 20 s pomocnik zabity, komunikat w stopce, aplikacja i następne menu działają |
| `throw` | menu pokazuje się bez pozycji tego rozszerzenia (Windows sam znosi wyjątek), pomocnik zostaje |
| `failfast` | pomocnik ginie, komunikat „The Windows menu could not be shown”, aplikacja żyje, następne menu na nowym pomocniku |
| Shift+F10 | menu w tym samym miejscu, to samo menu |
| trzy zaznaczone foldery | menu dla trzech elementów |
| zainstalowany MSIX (dev, z drzewa roboczego) | pomocnik startuje z `C:\Program Files\WindowsApps\…\PlainCommander.exe`, menu i `hang` jak wyżej |

Nie sprawdzone: skala 150% (menu ustawia punkt w pikselach ekranu, bez przeliczeń w pomocniku, ale na VM nie
zmieniano skali), pakiet Sklepu (ta sama ścieżka, zbudowany z innej tożsamości), okno Właściwości jako dziecko okna
aplikacji (zostaje samodzielne), pierwsze menu po starcie (czas ładowania wtyczek na prawdziwym komputerze).

## 11. Etap 3 — właściwości plików (2026-12-18)

**Zrobione: tylko właściwości.** Kolumna szczegółów (wymiary, data zdjęcia, czas nagrania, wersja programu) oraz
sortowanie i filtrowanie po niej czytają obsługę właściwości zainstalowaną w Windows (kodeki, Office, archiwizatory).
To ona ładuje cudzy kod do procesu, więc działa teraz w `PlainCommander.exe --details-host <pid>`:
`DetailsHostServer` (Core) czyta żądania wierszami i odpowiada do 8 naraz, `DetailsHostClient` (Core) jest
`IFileDetailsProvider` wołanym z wielu wątków roboczych. Klient: limit 15 s na plik (po nim pomocnik jest zabijany, a
najstarszy plik, domniemany winowajca, nie jest pytany ponownie, reszta idzie na nowy pomocnik), pomocnik, który ginie
sam, zabiera pliki, które trzymał (nie są pytane ponownie), a po 3 śmierciach w minutę klient odpuszcza na minutę.
Wyłącznik ten sam: `shellHost: false` czyta w procesie aplikacji. Testy: 11 w `DetailsHostTests`.

**Pomiar (VM, 3000 plików: 1500 JPG i 1500 DLL, 8 wątków, wiele przebiegów):** w procesie 842 µs na plik, przez
pomocnika 925 µs (ok. 10% więcej, czyli ok. 80 µs na rozmowę); zimny start pomocnika nie jest zauważalny. Pełny odczyt
2909 plików przy sortowaniu po kolumnie: 4,7 s.

**Sprawdzone na VM:** kolumna wymiarów pokazuje wartości, sortowanie po niej czyta wszystko, zabicie pomocnika w
trakcie kosztuje 8 plików (log: „The details host ended while reading 8 files”), aplikacja żyje, nowy pomocnik
startuje sam, po wyjściu z aplikacji nie zostaje żaden proces.

**Ikony: zostają w procesie aplikacji.** Powód: ikony typów plików czyta się z rejestru bez dotykania dysku
(`SHGFI_USEFILEATTRIBUTES`), a ikony `.exe`, `.lnk`, `.ico` z zasobów pliku, bez obsługi rozszerzeń innych
producentów. Przeniesienie ich wymagałoby przesyłania bitmap (4 KB na ikonę) i dałoby mało. Do przemyślenia, gdyby
ktoś zgłosił awarię przy ikonie.

Nie sprawdzone: rzeczywista wadliwa obsługa właściwości (symulowałem śmierć procesu, nie awarię kodeka), pakiet
Sklepu.

## 12. Etap 4 — otwieranie plików i kosz przez powłokę (2026-12-18)

**Zrobione:** Enter na pliku (`ShellExecute`) i silnik Kosza Windows (`IFileOperation`, używany tylko dla elementów,
których nasz szybki kosz nie bierze: synchronizowane, za duże, inny wolumin) działają w
`PlainCommander.exe --actions-host <pid>`. Jeden długo żyjący pomocnik, każde żądanie we własnym wątku (pytanie Kosza
czeka na człowieka i nie wstrzymuje otwierania). `ShellActionsClient` (Core): `OpenAsync` z limitem 5 min (zgoda UAC
potrafi trwać), `RecycleAsync` bez limitu. **Anulowanie kasowania zabija pomocnika** (wcześniej Cancel w trakcie pracy
powłoki nic nie dawał). Wyjątki wracają jako te same typy (`Win32Exception` z kodem, `IOException`), więc komunikaty
w aplikacji się nie zmieniły. Pomocnik jest zabijany bez drzewa procesów: to, co otworzył, jest użytkownika. Po
zamknięciu aplikacji pomocnik kończy to, co robi (do 2 min), i wychodzi. F4 (edytor) i wiersz poleceń zostają w
aplikacji: uruchamiają program użytkownika, nie obsługę typu pliku. Ten sam wyłącznik `shellHost`.

**Sprawdzone na VM:** Enter na `small.txt` otwiera Notatnik na wierzchu, jego rodzicem jest pomocnik; po zamknięciu
aplikacji pomocnik znika, a Notatnik zostaje; Kosz o pojemności 1 MB i plik 5 MB: pytanie Windows „Ten plik jest za
duży…” pojawia się nad oknem aplikacji (okno należy do pomocnika), „Nie” daje to samo okno błędu (0x80270000) co w
procesie aplikacji; Cancel przy otwartym pytaniu kończy pomocnika i oba okna, plik zostaje, aplikacja żyje. Testy:
12 w `ShellActionsHostTests`.

**Nie sprawdzone:** zgoda UAC przy uruchamianiu pliku wymagającego administratora, prawdziwy zawieszony typ pliku,
pakiet Sklepu. Czas Enter → program: nie mierzony osobno (pomocnik jest już uruchomiony po pierwszym użyciu; pierwsze
otwarcie w sesji płaci start procesu).

## 13. Polecenia aplikacji pakietowych w menu (2026-12-19)

**Problem.** Klasyczny `IContextMenu` (jedyne, co budowaliśmy) nie zawiera poleceń, które aplikacje ze Sklepu
deklarują w manifeście (`windows.fileExplorerContextMenus`, klasa COM z `IExplorerCommand`): „Edytuj w Notatniku”,
„Otwórz w Terminalu”, „Edytuj za pomocą Painta / Clipchampa / Zdjęć”. Eksplorator dokłada je do własnego menu.
Zmierzone na VM (Windows 11, build 26300): w zrzucie klasycznego menu ich nie było, choć sześć pakietów je rejestruje.
Files obsługuje to osobno (`Files.App.Server`, `ModernContextMenuBackend`), my do wersji 1.17.1 nie.

**Zrobione.** `PackagedMenu` (App) dokłada te polecenia do tego samego menu, w tym samym procesie, który je buduje
(pomocnik; przy wyłączonym `shellHost` aplikacja). Podział:
- Core `PackagedMenuCatalog`: czysta logika. Czyta manifest (`ReadManifest`), trzyma polecenia według typów pozycji
  (`*`, `.txt`, `Directory`, `Drive`, `Directory\Background`) i dobiera te, które pasują do **każdej** zaznaczonej
  pozycji, pogrupowane według aplikacji. 19 testów (`PackagedMenuCatalogTests`), w tym prawdziwe manifesty Notatnika
  i Terminala.
- App `PackagedMenu`: lista pakietów z `PackageManager.FindPackagesForUser` (publiczne API; Files używa
  nieudokumentowanego `Windows.Internal.FileExplorerAppExtension`), manifest czytany tylko tam, gdzie występuje
  nazwa rozszerzenia. Katalog buduje się **raz na proces, w tle** (pomocnik zaczyna od razu po starcie). Polecenie
  tworzone przez `Type.GetTypeFromCLSID` + `IInitializeCommand`, potem `GetState` / `GetFlags` / `GetTitle`,
  podpolecenia przez `EnumSubCommands` (do głębokości 3). Pozycje dostają identyfikatory od 0x8000, nad zakresem
  klasycznym (1–0x7FFF), i trafiają przed pierwszy separator menu (przy czasownikach otwierania). Aplikacja z jednym
  poleceniem pokazuje je wprost, z kilkoma — w podmenu o jej nazwie.
- Odporność: wszystkie aplikacje razem mają 3 s (`CoEnableCallCancellation` + `CoCancelCall` przerywają wywołania
  do innych procesów); aplikacja, która nie zdąży, trafia na minutę na listę „zawieszonych” i jest pomijana. Katalog
  nie gotowy w 3 s = pierwsze menu bez tych poleceń, następne już z nimi. Wyjątki z jednego polecenia nie psują
  reszty menu. Pętla w kodzie, który działa w naszym procesie, zostaje sprawą pomocnika: po 20 s jest zabijany.
- Pierwszy plan: polecenie wraca, zanim okno aplikacji się pojawi (Notatnik podnosi się chwilę później). Pomocnik,
  który odpowiedziałby od razu, oddałby pierwszy plan aplikacji i okno Notatnika tylko migałoby na pasku. Dlatego po
  `Invoke` pomocnik czeka (do 1,5 s) aż pierwszy plan przejdzie do innego procesu; wcześniej woła
  `AllowSetForegroundWindow(ASFW_ANY)` i `CoAllowSetForegroundWindow` na poleceniu.

**Sprawdzone na VM** (wersja Debug i podpisany MSIX z tożsamością pakietu, 1.17.99 zbudowane tylko do testu, potem
usunięte i przywrócone 1.17.1): menu pliku `.txt` ma „Edytuj w Notatniku” i „Zapytaj funkcję Copilot”, `.png` także
Clipchamp, Paint i Zdjęcia, folder „Otwórz w Terminalu”; Notatnik otwiera `a.txt` na wierzchu, Terminal startuje w
`C:\work\mt\dir`, Paint otwiera `b.png` także z pakietu MSIX. `FindPackagesForUser` działa pod tożsamością pakietu
bez dodatkowej zdolności w manifeście. Cały zestaw testów Core: 1138 zielonych.

**Nie sprawdzone / ograniczenia:** ikony pozycji (klasyczne mają je z `IContextMenu`, polecenia pakietowe na razie
bez), menu tła folderu (aplikacja pokazuje menu tylko dla zaznaczonych elementów), „widoczność” poleceń według
warunków, które Eksplorator czyta ze stanu pakietów (czytamy sam manifest), polecenia dostawców chmury (OneDrive),
prawdziwa zawieszona aplikacja (limit 3 s i lista „zawieszonych” nie zostały ani razu wywołane), czas budowy katalogu
na komputerze z setkami pakietów, skala ekranu 150%, wersja ze Sklepu.
