[English](README.md) | **Polski**

![Zając na pasku zadań podnosi palec, kiedy słyszy swoje imię, nad nim nagranie z zaznaczoną chwilą rozpoznania](docs/assets/banner.webp)

[![CI](https://github.com/hapole0n/petryk/actions/workflows/ci.yml/badge.svg)](https://github.com/hapole0n/petryk/actions/workflows/ci.yml)
[![Licencja: MIT](https://img.shields.io/badge/licencja-MIT-000080)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-008080)](Directory.Build.props)
[![Windows 11](https://img.shields.io/badge/Windows-11-d02020)](docs/INSTALL.md)

Petryk to pikselowy zając, który siedzi w pustej części paska zadań Windows. Pokazuje, ile zostało z limitu użycia Claude w oknie
pięciogodzinnym i siedmiodniowym, i podnosi palec, kiedy ktoś powie "Patrick", "Patryk" albo "Петрик". W teście z 6 grudnia, na głosach
syntetycznych, usłyszał 237 z 320 zawołań i pomylił się 2 razy w ciągu 2 godzin.

**Mikrofon jest włączony przez cały czas, kiedy widżet działa.** Dźwięk nie jest zapisywany ani wysyłany, a imię rozpoznaje sam
komputer. Mikrofon można wyłączyć w menu. Limity pochodzą z internetu: widżet pyta o nie firmę Anthropic i używa do tego logowania Claude
Code, które już jest na komputerze. Szczegóły są w części [Prywatność](#prywatność). To mój własny projekt, niezwiązany z firmą Anthropic.

Baner powstał z prawdziwego uruchomienia: detektor dostał plik WAV z górnego okna, a jego odpowiedzi poruszyły zającem. Pasek z liczbami
to zrzut ekranu z Windows 11, tylko zając jest na nim narysowany od nowa.

## Co pokazuje

![Sześć stanów widżetu na zrzutach paska zadań Windows 11](docs/assets/states.webp)

![Zrzuty ekranu: okno po kliknięciu, menu i test mikrofonu z jednym zdarzeniem](docs/assets/windows.png)

Po kliknięciu otwiera się okno z dokładnymi godzinami, prawy przycisk otwiera menu. Test mikrofonu pokazuje, co słyszy detektor, więc
czułość można dobrać do pokoju. Program można wypróbować na zmyślonych liczbach:

```powershell
git clone https://github.com/hapole0n/petryk.git
cd petryk
dotnet run --project src\Petryk -- --demo
```

Potrzebny jest Windows 11 i .NET SDK 10. Instalację z modelami i uruchamianiem po zalogowaniu opisuje [docs/INSTALL.md](docs/INSTALL.md).
Filmy z tej strony jako mp4 leżą w [wydaniu](https://github.com/hapole0n/petryk/releases). Gotowego exe tam nie ma, bo tej wersji nikt
jeszcze nie sprawdził na prawdziwym pasku.

## Jak rozpoznaje imię

```mermaid
flowchart LR
    M[Mikrofon, 16 kHz] --> K[Wykrywacz słów, co 20 ms]
    M --> V[Silero VAD: czy ktoś mówi]
    V -->|tylko wtedy| U[Vosk, ukraiński]
    K --> E[Zdarzenie]
    U --> E
    E --> F[Palec w górze, dopóki mówisz]
```

Porównałem 310 ustawień trzech silników (sherpa-onnx, Vosk, Whisper) na syntetycznej mowie w czterech językach. Było to 320 zawołań,
45 minut podobnych słów i 1,97 godziny tła bez imienia.

![Usłyszane zawołania i fałszywe alarmy na godzinę dla ustawień, wybrane jest zaznaczone](docs/assets/engines.png)

| Silnik | Usłyszane zawołania | Fałszywe alarmy na godzinę | Opóźnienie |
|---|---|---|---|
| Vosk w czterech językach, lista słów | 98,4 % | 311,7 | 0,0 s |
| Vosk w czterech językach, pełny model języka | 85,9 % | 1,0 | 0,17 s |
| Whisper tiny po detektorze mowy | 67,5 % | 0 | 3,6 s |
| Sam wykrywacz słów | 49,4 % | 1,0 | 0,39 s |
| **Wykrywacz i ukraiński Vosk, tak jak w widżecie** | **74,1 %** | **1,0** | **0,34 s** |

Ustawienie, które słyszy prawie wszystko, w zwykłej rozmowie słyszy imię także pięć razy na minutę. Cztery modele Vosk z pełnym
modelem języka wypadły lepiej niż mój wybór, przy tej samej liczbie fałszywych alarmów. Nie wziąłem ich ze względu na pamięć: cztery modele
zajęły 638 MB (pomiar z listą słów), a wykrywacz z jednym modelem 260 MB. Wykrywacz zna angielską pisownię, więc znajduje "Patrick" i większość "Patryk". Vosk dokłada formę ukraińską. Rosyjski wypada słabo, 18 %.

![Usłyszane zawołania w każdym języku, dla obu silników osobno i razem](docs/assets/languages.png)

Mój głos okazał się trudniejszy od testu. Na nagraniu z 14 zawołaniami pierwsza wersja usłyszała 3. Angielski model zapisuje moje
"Petryk" jako BADRICK albo BATHRIC. Po dodaniu trzech takich pisowni słyszy 8 z 14, na tym samym nagraniu, z którego je wybrałem.
Wszystkie liczby są w [docs/WAKE_WORD.md](docs/WAKE_WORD.md) (po angielsku).

Sam detektor można sprawdzić na Linuksie, bez widżetu:

```bash
tools/get-models.sh                                                      # 20 MB, z kontrolą SHA-256
dotnet run --project src/Petryk.Listen -- tests/data/calls.wav --scores
```

```text
  event {"t":5.32,"src":"kws","kw":"PATRICK"}      Patryku, chodź tutaj!
  event {"t":12.46,"src":"kws","kw":"PATRICK"}     Patrzę przez okno i widzę patrol.
  event {"t":20.08,"src":"kws","kw":"PATRICK"}     Patrick, come here please.
```

Trzy zdarzenia w 26 sekundach, zdania po prawej dopisałem. Drugie to fałszywy alarm: "Patrzę" zaczyna się jak imię. Wśród 1049 klipów
z takimi słowami zając zareagował na 1,9 %. To zdanie zostało w banerze.

## Jak znajduje miejsce

![Na pasku przybywa ikon, widżet przechodzi w małą postać, chowa się i wraca obok przycisku pogody](docs/assets/place.webp)

Windows 11 nie ma interfejsu dla programów, które chcą stać na pasku zadań. Widżet pyta więc UI Automation o przycisk Start i o to, co
sięga najdalej w prawo po jego lewej stronie. Wolne jest to, co leży pomiędzy. Pełna postać potrzebuje 376 pikseli przy 125 %, mała 186,
a jeśli nie mieści się żadna, zając się chowa. Nowe miejsce liczy się po dwóch jednakowych odczytach, dzięki czemu nic nie skacze,
kiedy ikony się przesuwają.

Pozycje w filmie pochodzą z tych samych funkcji co w widżecie, a sam pasek jest narysowany.
Wątki, zawieszony Explorer i pamięć są opisane w [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Zając

![Wszystkie siedem animacji zająca](docs/assets/animations.webp)

Ma dziesięć klatek zapisanych w plikach tekstowych, jedna cyfra to jeden piksel (`assets/sprites/src`). Skrypt sprawdza je i składa w atlas.
Program powiększa je tylko o liczby całkowite, dlatego każdy piksel zostaje kwadratem. Rysunek podniesionego palca zmienił się 26 grudnia.
Na zrzutach z 6 grudnia w `docs/screenshots` i `docs/acceptance` widać jeszcze pierwszy.

## Co poszło nie tak i co zmieniłem

| Co się stało | Co zmieniłem |
|---|---|
| Okno potomne paska, które przestaje odpowiadać, blokuje klikanie na całym pasku | Ma własny wątek, pilnuje go strażnik, a w zapasie jest drugi rodzaj okna, nad paskiem |
| Vosk zajmował coraz więcej pamięci: 511 MB po 24 minutach telewizji | Po 10 s mowy powstaje nowy obiekt: poniżej 315 MB, o 27 % więcej czasu procesora |
| Pojedyncze klipy zawyżały wynik wykrywacza: w jednym długim nagraniu zgubił 10 z 90 polskich zawołań | Zaczyna od nowa na początku każdej wypowiedzi, z ostatnią sekundą dźwięku |
| Pojedynczy plik exe rozpakowywał biblioteki do folderu tymczasowego, w którym może pisać inne konto | Biblioteki leżą obok exe |
| Instalator dalej odrzucał program z bibliotekami obok exe. Wyszło to przy przygotowaniu tego repozytorium | Kopiuje je i sprawdza, czy są |
| Napis "4 %" nie mówił, czy to zużyte, czy pozostałe | W widżecie stoi słowo "left" |
| Podniesiony palec był cienki i wyrastał ze środka pięści, więc wyglądał jak obraźliwy gest | Nowy rysunek: palec na brzegu pięści i odstawiony kciuk |
| Pusty pasek wyglądał tak samo jak brak liczby | Brak liczby to kreska, bez paska |

## Testy

```bash
dotnet test tests/Petryk.Core.Tests      # Linux, macOS, Windows
dotnet test tests/Petryk.Tap.Tests
dotnet test tests/Petryk.Tests           # Windows: rysowanie, mikrofon, wiersz poleceń
```

Na Linuksie, 26 grudnia 2026: przechodzi 415 testów rdzenia, jeden jest pominięty, bo wymaga Windows. Dwa z tych 415 sprawdzają detektor
na pliku `calls.wav`, od dźwięku do zdarzenia, a trzeci wyłącza i włącza mikrofon. Bez modeli te trzy też są pomijane. 9 testów programu dla wiersza stanu uruchamia go jako
prawdziwy proces. Projekty dla Windows kompilują się na Linuksie bez ostrzeżeń, ich testy działają tylko w CI na `windows-latest`.

Obrazy: `tools/film/record.sh` uruchamia prawdziwy kod, a `python tools/film/films.py` i `python tools/film/charts.py` rysują. Liczby są w
[results.json](results.json).

## Pliki

```text
src/Petryk.Core/     limity, słowo wywołujące, animacja, reguły miejsca
src/Petryk/          widżet: okno na pasku, WPF, mikrofon, ustawienia
src/Petryk.Tap/      mały program dla wiersza stanu, zapisuje limity
src/Petryk.Listen/   detektor dla plików WAV
tests/               oraz tests/data z czterema zdaniami
tools/kws-bench/     porównanie silników i jego wyniki
tools/sprites/       od plików tekstowych do atlasu
tools/recon/         skrypty, które wypisują, co stoi na pasku i jakie są mikrofony
docs/acceptance/     pomiary i zrzuty z Windows, grudzień 2026
```

## Prywatność

- **Mikrofon.** Jest otwarty, dopóki widżet działa, z przerwą na czas, kiedy ekran jest wygaszony. Pozycja "Microphone on" w menu go zamyka
  i po ponownym uruchomieniu zostaje on zamknięty, aż ktoś go włączy.
- **Dźwięk.** W pamięci jest około 10 sekund. Nic nie trafia na dysk i nic nie jest wysyłane. Tylko ustawienie diagnostyczne, domyślnie
  wyłączone, zachowuje ostatnie zawołanie w pliku.
- **Dziennik.** Zapisuje tylko godzinę i usłyszaną formę imienia, nigdy innych słów.
- **Limity.** Co 150 sekund widżet czyta z pliku token logowania Claude Code i wysyła go do `api.anthropic.com`, nigdzie indziej. Tokenu
  nie zapisuje i nie pokazuje w dzienniku.

## Ograniczenia

- Adres, pod którym program pyta o limit, nie ma dokumentacji. Może się zmienić albo zniknąć w każdej chwili.
- Jeden głos, jeden laptop, jeden pasek na dole głównego ekranu.
- Mowa w teście jest syntetyczna, telewizor i pogłos dodał program. W hałasie słychać 43 % zawołań zamiast 74 %.
- Sam widżet działał ostatnio 7 grudnia 2026. Potem podzieliłem kod na projekty i od tego czasu uruchamiane były tylko testy, a na
  prawdziwym pasku nikt go jeszcze nie oglądał. Wyłącznik mikrofonu powstał 26 grudnia i był testowany bez prawdziwego mikrofonu. Na macOS nic nie było sprawdzane.

## O projekcie

Projekt własny, grudzień 2026. Commity z 5-7 grudnia mają prawdziwe daty pracy, usunięte zostały z nich notatki i nagrania.
Wszystko inne ma datę dnia, w którym powstało.

Kod: [MIT](LICENSE). Zając: [CC BY 4.0](assets/sprites/LICENSE.md). Użyte biblioteki i modele: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
Czcionki na obrazach: Liberation, SIL Open Font License. Głosy w `calls.wav`: Piper, uczone na nagraniach CC0.
Kontakt: [mail@kropyva.com](mailto:mail@kropyva.com)
