# Przegląd kodu pod kątem optymalizacji

Data: 2026-12-20. Zakres: kod aplikacji w `src/` i `evals/Ass.Evals` (około 19 tys. linii), bez testów.

Przegląd był wyłącznie statyczny: kod został przeczytany, nic nie zostało uruchomione ani zmierzone. Każdy koszt poniżej jest oszacowaniem
na podstawie tego, jak często dany fragment się wykonuje i co wywołuje. Przed większą zmianą warto go zmierzyć.

Ścieżki są podane względem `src/`, chyba że zaznaczono inaczej. Wpływ: **wysoki** (odczuwalny w każdej turze lub rosnący z rozmiarem repo),
**średni** (odczuwalny przy konkretnym narzędziu lub komendzie), **niski** (porządki, mikrosekundy).

## Podsumowanie i kolejność prac

Pięć rzeczy, od których warto zacząć, bo działają w każdej turze albo rosną z rozmiarem repo:

1. **Przeładowanie całej solucji Roslyn co turę i po większości komend shell.** Najdroższa pojedyncza operacja w aplikacji. Dwa tanie pierwsze kroki: nie wyrzucać
   czystego stanu w `BeginTurn` oraz uruchamiać `Prefetch` zaraz po `Invalidate()`. Trzeci, równie tani: nie traktować `2>&1` i potoków do `tail`/`head`/`grep` jako zmian źródeł.
2. **Rozmiar definicji narzędzi (67 narzędzi, około 38 tys. znaków opisów) wysyłany z każdym żądaniem.** Rejestracja warunkowa grup EF, bazy wiedzy i OpenSpec oraz krótsze opisy.
   Wymaga przebiegu evali, bo wpływa na dobór narzędzi.
3. **`grep` i `glob`: brak cache `.gitignore`, interpretowane regexy, czytanie całych plików.** Najczęściej używane narzędzia agenta; trzy lokalne zmiany o niskim ryzyku.
4. **Wypisywanie odpowiedzi znak po znaku w `StreamingRenderer`.** Około 10 linii zmiany, odczuwalne przy każdej odpowiedzi.
5. **Checkpoint: 7 procesów git na turę, także dla tur tylko do odczytu, i refy rosnące bez końca.** Cache dwóch wartości, pomijanie niezmienionego drzewa i retencja.

Szybkie poprawki o niskim ryzyku, które można zrobić przy okazji: cache ustawień w `SettingsProvider` (zgłoszone niezależnie w trzech warstwach), krótki wynik `edit_file`
zamiast pełnego diffa, usunięcie pętli `GetAsync` w przypomnieniu wniosków, przerwanie ekspansji hierarchii wywołań po osiągnięciu limitu, `ExistsAsync` w `IFileSystem`,
wczesne wyjście z rejestracji OpenTelemetry bez eksportera.

Większe zmiany projektowe, które wymagają decyzji: przyrostowe odświeżanie workspace zamiast „workspace na turę”, przycinanie starych wyników narzędzi w historii,
zmiana formatu pliku sesji, liczniki wniosków w pliku pobocznym, retencja checkpointów (wpływa na `/undo`).

Przy okazji przeglądu znaleziono 14 błędów niezwiązanych z wydajnością. Są wypisane na końcu każdej sekcji. Najważniejsze: ucinana wskazówka stronicowania w `read_file`,
osierocony wątek czytający klawisze po Ctrl+C, wykrywanie pętli przerywające turę przy uzasadnionych identycznych wynikach, cache globa w `plan_verify` żyjący przez cały proces
oraz workspace nieprzeładowywany po `dotnet build`, który robi restore.

Czego ten przegląd nie obejmuje: żadnych pomiarów ani profilowania, wewnętrznego zachowania harnessu MAF (gdzie wstrzykuje prompt trybu, czy woła narzędzia współbieżnie)
ani kodu testów.


## Ass.Application i Ass.Domain

Warstwa to głównie cienkie handlery. Nie ma tu gorącego miejsca obciążającego procesor. Koszt bierze się z tego, że handlery wołają drogie
porty częściej, niż trzeba: pełne przejścia po drzewie plików, czytanie całych plików, procesy `git` i `dotnet`, migawki checkpointów.

### Komendy shell tylko do odczytu wyzwalają pełny checkpoint (średni)
- Gdzie: `Ass.Application/Features/Shell/ShellFeature.cs:10` (`RunShellCommand : IMutatingRequest`), `Ass.Application/Behaviors/CheckpointBehavior.cs:15-20`.
- Problem: każda komenda shell jest oznaczona jako zmieniająca, więc pierwsze `ls`, `git status` czy `git log` w turze czeka na
  `ICheckpointService.CreateAsync` (migawka drzewa, `commit-tree`, `update-ref`, czyli kilka procesów git). Tura, która tylko ogląda repo, i tak płaci za checkpoint.
- Zmiana: w `CheckpointBehavior` pominąć checkpoint dla komend przechodzących `IBuiltInCommandCheck.IsAllowedByBuiltInList` i nie oznaczać go
  wtedy jako wykonanego, żeby późniejsza prawdziwa zmiana nadal go dostała. Tylko lista wbudowana, nigdy wzorce dodane przez użytkownika.
- Ryzyko: lista wbudowana zawiera też `dotnet build` i `dotnet test`, które piszą do `bin/obj` i uruchamiają dowolny kod testów. Trzeba świadomie
  zawęzić wyjątek (np. do komend git tylko do odczytu, `ls`, `pwd`), bo to wpływa na `/undo`.
- Pewność: wysoka co do faktu, średnia co do kosztu.

### `plan_verify` sprawdza istnienie, czytając całe pliki, po jednym naraz (średni)
- Gdzie: `Ass.Application/Features/Plan/PlanVerifyFeature.cs:48-50`, `:60-62`, `:119-127`, `:145-162`.
- Problem: istnienie pliku jest badane przez `ReadAsync(path, 1, 1)`, które ładuje cały plik (do 10 MB), dekoduje go i dzieli na linie. Ścieżka
  `new:` robi to dwa razy. Wszystkie pozycje (do 100 plików, 100 symboli, 100 projektów) są sprawdzane sekwencyjnie. Nierozwiązany symbol kosztuje
  `GoToDefinitionAsync`, a potem przeszukanie całej solucji; kilka symboli o tym samym ostatnim członie powtarza to samo wyszukiwanie. Podpowiedzi
  liczą odległość Levenshteina do każdego pliku, za każdym razem zmieniając wielkość liter i alokując dwie tablice.
- Zmiana: dodać do `IFileSystem` tanie `ExistsAsync` (rozwiązanie ścieżki plus `File.Exists`/`Directory.Exists`). Sondy plików i projektów puścić
  z ograniczoną współbieżnością. Zapamiętywać `FindSymbolsAsync` po ostatnim członie nazwy w obrębie jednego żądania. W `SuggestPath` pomijać
  kandydatów o zbyt różnej długości.
- Ryzyko: niskie do średniego (nowa metoda portu, implementacja, fake w testach). Sprawdzanie symboli zostawić sekwencyjne.
- Pewność: wysoka.

### Sprawdzanie przestarzałych wniosków przechodzi całe drzewo dla każdej ścieżki (średni)
- Gdzie: `Ass.Application/Features/Lessons/LessonHealth.cs:18-23`, `:33-45`. Uruchamiane przez `/learn list` i `/learn prune`.
- Problem: dla każdej ścieżki wniosku `AnyPathExistsAsync` woła `GlobAsync` do dwóch razy. Każde wywołanie to niebuforowane przejście całego
  workspace z ponownym wczytaniem `.gitignore`. Najgorszy przypadek to właśnie przestarzały wniosek, gdzie nic nie pasuje i każde przejście idzie do końca.
- Zmiana: dla ścieżek dosłownych użyć taniej sondy istnienia, a `GlobAsync` zostawić dla wzorców z wildcardami. Dodać cache po wzorcu w obrębie żądania.
- Ryzyko: niskie. Wariant „wylicz raz i dopasuj w pamięci” nie może iść przez `GlobAsync("**/*")`, bo ten ma limit 1000 wyników i dałby fałszywe „przestarzałe”.
- Pewność: wysoka.

### `run_affected_tests` czyta projekty sekwencyjnie i powtarza przeszukiwanie grafu (średni/niski)
- Gdzie: `Ass.Application/Features/Build/TestingFeature.cs:225-232`, `:85-98`, `:127-141`.
- Problem: do 300 plików `.csproj` czytanych po jednym. Dla każdego zmienionego pliku skanowane i sortowane są wszystkie projekty, a potem dla
  każdego projektu testowego rusza świeże DFS. Pięćdziesiąt zmienionych plików w jednym projekcie powtarza identyczne przeszukanie pięćdziesiąt razy.
- Zmiana: czytać projekty współbieżnie, zapamiętać listę zależnych po ścieżce właściciela, posortować projekty raz.
- Ryzyko: niskie (`Plan` to czysta funkcja pokryta testami). Zysk przysłania zwykle samo `dotnet test`.
- Pewność: wysoka co do nadmiaru pracy, średnia co do odczuwalnego zysku.

### Podgląd i zastosowanie formatowania czytają pliki 2–3 razy i wołają git raz na plik (średni/niski)
- Gdzie: `Ass.Application/Features/Build/FormatFeature.cs:160-164`, `:142-151`, `:191`, `:204-208`.
- Problem: plik jest ładowany raz na sprawdzenie istnienia i drugi raz na hash. Przy zastosowaniu `git.DiffAsync` rusza osobno dla każdego pliku, czyli do 50 procesów git po kolei.
- Zmiana: hashować przy pierwszym odczycie i dodać przeciążenie `DiffAsync` dla wielu ścieżek (jedno `git diff -- f1 f2 ...`).
- Ryzyko: niskie. Jeden diff przychodzi w kolejności gita, nie listy plików.
- Pewność: wysoka.

### `repo_map` renderuje obie postaci tekstu dla każdego pliku (średni/niski)
- Gdzie: `Ass.Application/Features/Code/RepoMapFeature.cs:66-76`, `:78-83`, `:111-125`.
- Problem: pętla buduje blok szczegółowy i zwięzły dla każdego pliku solucji, także po wyczerpaniu budżetu znaków, bez wcześniejszego wyjścia.
  Lista rankingowa jest skanowana od nowa dla każdego projektu. `Score` zmienia wielkość liter ścieżki także wtedy, gdy nie ma słów `focus`.
- Zmiana: budować blok szczegółowy tylko dopóki może się zmieścić, przerwać po wyczerpaniu budżetu, pogrupować pliki po projekcie raz.
- Ryzyko: niskie. Licznik „N more file(s) omitted” liczy się z `totalFiles - chosen.Count`, więc wcześniejsze wyjście go nie psuje.
- Pewność: wysoka.

### Wyjście builda i testów jest dzielone i parsowane kilka razy (niski/średni)
- Gdzie: `Ass.Application/Features/Build/MSBuildOutputParser.cs:19-21`, `:30-36`; `DotnetTestOutputParser.cs:51-115`; wywołania w `BuildFeature.cs:129-130` i `TestingFeature.cs:198-199`, `:243-244`.
- Problem: to samo wyjście trafia do dwóch parserów, każdy dzieli je na linie osobno. Wzorzec MSBuild zaczyna się od leniwego `(?<file>.+?)`
  z `IgnoreCase`, więc każda linia bez diagnostyki (większość wyjścia `dotnet test`) jest skanowana z nawrotami.
- Zmiana: wstępny filtr (pomijać linie bez „error” i „warning”), podział na linie raz dla obu parserów. Opcjonalnie `[GeneratedRegex]` zamiast `RegexOptions.Compiled`.
- Ryzyko: niskie. Wyjście ma limit 1 MB i dominuje sam proces `dotnet`.
- Pewność: średnia.

### Drobniejsze (niski)
- **Ustawienia czytane przy każdej komendzie shell:** `LoadAsync` czyta `appsettings.json` i buduje konfigurację od nowa, a handlery potrzebują
  tylko `ShellTimeout` i `ShellMaxOutputBytes`. W `RunAffectedTestsHandler` do 8 razy w jednym żądaniu (`TestingFeature.cs:240`). Najlepsza poprawka
  jest w infrastrukturze: cache w `SettingsProvider` po czasie modyfikacji i rozmiarze pliku.
- **Polityka komend liczona 2–3 razy na komendę:** `CommandPolicyBehavior.cs:18`, `ShellFeature.cs:25` i `Ass.Agent/Tools/ApprovalSupport.cs:138-156`.
  Redundancję warto zostawić ze względów bezpieczeństwa, a `Evaluate` przyspieszyć jednoelementową pamięcią ostatniego wyniku.
- **Refleksja w `LoggingBehavior` przy każdym żądaniu:** `Common/ResultFactory.cs:24-29` robi niebuforowane `GetProperty("Error")`. Wystarczy
  statyczny generyczny akcesor budowany raz na typ.
- **Wyjście EF skanowane wielokrotnie:** `EfOutputParser.cs:27-39`, `:91`. `IsToolMissing` wołać tylko przy niezerowym kodzie wyjścia.
- **`nuget_add`:** `NuGetFeature.cs:205-223` alokuje tabelę LCS do 3001 × 3001 (około 36 MB) dla diffa jednej linii. Odciąć wspólny prefiks i sufiks.
- **`lessons_search` czeka na zapis liczników:** `Lessons/LessonsFeature.cs:18-20`. `MarkUsedAsync` przeładowuje i zapisuje każdy trafiony plik przed zwróceniem wyniku.

### Błędy zauważone przy okazji (nie wydajnościowe)
1. **Cache globa w `plan_verify` żyje przez cały proces.** `PlanVerifyFeature.cs:43` trzyma `_globCache` jako pole instancji, a handlery są singletonami
   (`DependencyInjection.cs:17`). Podpowiedzi stają się nieaktualne po utworzeniu lub zmianie nazwy pliku, a słownik nie jest bezpieczny wątkowo. Powinien być zmienną lokalną w `Handle`.
2. **Hash przy formatowaniu obejmuje tylko część dużych plików.** `FormatFeature.cs:147-148` hashuje tekst obcięty do 2000 linii, więc zmiany dalej nie wyzwalają `format.stale`.
3. **Podpowiedzi ścieżek gubią pliki w większych repo.** `PlanVerifyFeature.cs:151` woła `GlobAsync("**/*" + ext)`, który kończy na pierwszym 1000 trafień.

### Sprawdzone i bez uwag
Behaviory walidacji i polityki, `Guard`, regexy walidacyjne (statyczne, skompilowane, zakotwiczone), `DotnetTestOutputParser` (limity i timeouty),
deduplikacja w parserach MSBuild i formatowania, `FormatPreviewStore` (16 wpisów), limity buforowania wyjścia we wszystkich handlerach shell,
handlery przelotowe (Files, Git, Code, Navigation, Refactoring, Knowledge, OpenSpec, Session), `Result` w `Ass.Domain`.

## Ass.Agent (pętla agenta, narzędzia, prompty)

Tu największy koszt to tokeny wysyłane do modelu przy każdym wywołaniu, a nie czas procesora.

### Definicje narzędzi są około 5 razy większe od system promptu i idą z każdym żądaniem (wysoki)
- Gdzie: `Ass.Agent/Tools/ToolCatalog.cs:74-121` i wszystkie pliki `ToolCatalog.*.cs`; przekazywane bezwarunkowo w `Ass.Agent/Runtime/HarnessAgentFactory.cs:56`.
- Problem: zarejestrowanych jest 67 narzędzi. Ich opisy to około 22,5 tys. znaków, a 169 opisów parametrów to kolejne 16 tys., przed narzutem schematu JSON
  i narzędziami samego harnessu. `SystemPrompt.md` ma dla porównania 7,3 tys. znaków. Wszystkie narzędzia są obecne zawsze, także gdy nie mogą działać:
  6 narzędzi EF w repo bez EF, 3 narzędzia bazy wiedzy bez `KnowledgeBasePath`, 3 narzędzia OpenSpec bez katalogu `openspec/`. Część opisów to długie
  listy ograniczeń, które mają znaczenie tylko przy błędzie, a te same opisy parametrów (`path`/`line`/`column`/`qualified_name`) powtarzają się w około 14 narzędziach.
- Zmiana: rejestrować grupy narzędzi warunkowo przy budowie agenta (EF tylko gdy projekt odwołuje się do EF Core, baza wiedzy tylko gdy skonfigurowana,
  OpenSpec tylko gdy istnieje katalog). Skrócić opisy do jednego–dwóch zdań i przenieść „Limits:” do komunikatów błędów. Skrócić powtarzane opisy parametrów.
- Ryzyko: średni nakład. `ComputeConfigHash` (`HarnessAgentFactory.cs:84`) uwzględnia nazwy narzędzi, więc zmieniony zestaw czyni zapisane sesje
  niezgodnymi przy `/resume`; rejestracja warunkowa musi być deterministyczna dla workspace. Krótsze opisy mogą pogorszyć dobór narzędzi i wymagają przebiegu evali.
- Pewność: wysoka co do rozmiarów (liczba znaków policzona ze źródeł, tokeny niezmierzone), średnia co do tego, ile da się uciąć bez straty jakości.

### Historia rozmowy nie jest przycinana, a każdy wynik narzędzia może mieć 12 tys. znaków (wysoki)
- Gdzie: `Ass.Agent/Runtime/HarnessAgentFactory.cs:72` (kompaktowanie harnessu wyłączone), limity w `Ass.Agent/Tools/ToolOutput.cs:10-11`.
- Problem: każde wywołanie modelu wysyła ponownie wszystkie wcześniejsze wyniki narzędzi z sesji, więc tokeny wejściowe rosną z liczbą wywołań. Stare
  wyniki (odczyty plików, grepy, wyjścia buildów) zostają w całości, choć są nieaktualne po edycji pliku lub ponownym buildzie. Jedyną ulgą jest `/compact`.
- Zmiana: tanie przycinanie starych wyników niezależnie od streszczania: zastępować jednolinijkowym znacznikiem wyniki starsze niż N wywołań albo
  zdezaktualizowane (odczyt pliku, który potem edytowano; starszy wynik `build_project`). Robić to partiami przy progu, żeby rzadko unieważniać cache promptu.
- Ryzyko: średnie do wysokiego. Przepisanie historii unieważnia cache od punktu zmiany i musi zachować pary wywołanie–wynik.
- Pewność: średnia.

### `edit_file` odsyła modelowi cały diff, który ten właśnie wysłał w argumentach (średni)
- Gdzie: `Ass.Agent/Tools/ToolCatalog.cs:156`; ten sam wzorzec w `ToolCatalog.Testing.cs:118-119` (`apply_format_code`).
- Problem: wywołanie zawiera już `old_text` i `new_text`, a wynik powtarza oba jako diff (do 12 tys. znaków) i zostaje w historii do końca sesji.
- Zmiana: zwracać `Edited <path> (+a -r), N wystąpień, linie x-y`. Pełny diff zostawić tylko dla `replace_all=true` albo obciąć do kilkuset znaków.
- Ryzyko: niskie. Trzeba zaktualizować `SystemPrompt.md:50` i opis narzędzia oraz sprawdzić, czy CLI nie renderuje wyniku jako diffa.
- Pewność: wysoka co do duplikacji.

### `read_file` czyta do 2000 linii, ale wyjście jest cięte na 12 tys. znaków razem z informacją o stronicowaniu (średni)
- Gdzie: `Ass.Agent/Tools/ToolOutput.cs:75-85` (informacja dopisywana w linii 83, potem `Bound` w 84 zostawia tylko początek).
- Problem: dla plików powyżej około 300 linii C# tekst jest cięty w połowie linii i kończy się ogólnym „output truncated”, a konkretna wskazówka
  „read more with offset_line and max_lines” jest zawsze usuwana. Model musi zgadywać następny offset, co kosztuje dodatkowe wywołania. To także błąd funkcjonalny.
- Zmiana: ciąć na granicy linii wewnątrz `File()` i kończyć jawnym `[showing lines a-b of N; continue with offset_line=b+1]`.
- Ryzyko: niskie.
- Pewność: wysoka.

### Przypomnienie wniosków czyta katalog kilka razy przed pierwszym żądaniem tury (średni)
- Gdzie: `Ass.Agent/Runtime/AgentRunner.cs:162-173`, `Ass.Agent/Runtime/LessonRecall.cs:30-32`, `:40-51`.
- Problem: `RecallAsync` dostaje pełne obiekty `Lesson`, ale zwraca tylko id, po czym `AgentRunner.cs:170` woła `GetAsync(id)` po kolei tylko po tytuły,
  które już miał. Dla wniosku wspólnego każde `GetAsync` ładuje oba katalogi od nowa. Potem `MarkUsedAsync` czyta i przepisuje każdy plik. Wszystko to
  dzieje się przed wysłaniem żądania, więc opóźnia pierwszy token w plan mode.
- Zmiana: niech `LessonRecall.Format` zwraca id z tytułem i usunąć pętlę `GetAsync`. `MarkUsedAsync` uruchamiać po turze albo bez czekania.
- Ryzyko: niskie.
- Pewność: wysoka.

### Pozostałe (średni/niski i niski)
- **System prompt zawiera sekcje nieistotne dla większości repo:** OpenSpec to około 2 tys. z 7,3 tys. znaków `SystemPrompt.md` (`:40-46`), do tego baza wiedzy
  (`:35-38`). Te same reguły powtarzają się w system prompcie, prompcie trybu i opisie narzędzia. Włączać sekcje tylko, gdy funkcja jest obecna.
- **Podagent `explore` traci całą pracę przy timeoucie:** `Ass.Agent/Tools/ExploreSubAgent.cs:20-21`, `:40`, `:52-55`. Po 60 s główny agent dostaje sam błąd
  i zwykle powtarza szukanie. Zrobić końcowe wywołanie bez narzędzi z prośbą o odpowiedź z tego, co znaleziono, i dać podagentowi mniejsze limity wyjścia.
- **Sesja serializowana do napisu i ponownie kodowana w drugim JSON-ie co turę:** `AgentRunner.cs:363-368` (szczegóły w sekcji o persystencji).
- **Kompaktowanie używa głównego modelu, choć istnieje ścieżka modelu pomocniczego:** `Ass.Agent/Runtime/ConversationCompaction.cs:123` woła `clients.Create(s)`.
  Może to świadomy wybór jakości, bo streszczenie jest potem jedyną pamięcią agenta.
- **Drobny narzut w pętli tury:** `AgentRunner.cs:316-324` (`CallKey` serializuje wszystkie argumenty, łącznie z pełną treścią `write_file`, i trzyma je do końca tury),
  `:243` (tryb sprawdzany przy każdym approvalu), kilkukrotne `res.Result?.ToString()`.
- **Podgląd przy `git_commit` robi trzy zapytania git po kolei:** `Ass.Agent/Tools/ApprovalSupport.cs:110-121`.
- **Brak jawnego timeoutu sieci i polityki ponowień na kliencie czatu:** `Ass.Agent/Providers/BuiltInProviders.cs:44-52`. Timeout musiałby być bezczynności, nie całkowity.

### Błędy zauważone przy okazji
1. **Wskazówka stronicowania w `read_file` jest ucinana** (`ToolOutput.cs:83-84`), opisane wyżej.
2. **`_formatPreviews` nie jest czyszczone na początku tury** (`ToolCatalog.Testing.cs:14`, `:43`), choć komunikat błędu mówi, że id „może należeć do wcześniejszej tury”.
3. **Wykrywanie pętli traktuje każdy identyczny wynik jako powtórzenie** (`AgentRunner.cs:210`), więc cztery uzasadnione identyczne wywołania z rzędu
   (np. `git_status` na czystym repo) przerywają turę z `agent.loop_detected`.

### Sprawdzone i bez uwag
Stabilność system promptu względem cache (stałe wejście, notatki o wnioskach i kompaktowaniu idą przed wiadomością użytkownika), deterministyczna kolejność
narzędzi, ścieżka strumieniowania w `PumpAsync`, ograniczone cache podglądów (32 i 16 wpisów), renderery wyjścia, rejestracje DI (same singletony),
brak sync-over-async w całym `Ass.Agent`.

## Ass.Infrastructure.Roslyn i Ass.Infrastructure.Refactoring

Dominujący koszt to częstotliwość wyrzucania i ponownego otwierania workspace MSBuild: raz na turę, po większości komend shell i po zmianie nazwy pliku.

### Cały workspace jest wyrzucany i ładowany od nowa na początku każdej tury (wysoki)
- Gdzie: `Ass.Infrastructure.Roslyn/Workspace/RoslynWorkspaceService.cs:94-101` (`BeginTurn`), wołane z `Ass.Cli/Adapters/WorkspaceTurnHooks.cs:14-15`;
  prefetch na starcie w `Ass.Cli/Startup/StartupCoordinator.cs:41`.
- Problem: `BeginTurn` bezwarunkowo usuwa załadowany stan, a `Prefetch` ładuje tę samą solucję od nowa (`MSBuildWorkspace.Create()` plus `OpenSolutionAsync`),
  gubiąc wszystkie kompilacje i drzewa składni. Jeśli prefetch ze startu zdążył się skończyć przed pierwszym promptem, ta praca jest wyrzucana i powtarzana.
  Pierwsze narzędzie Roslyn w każdej turze czeka na przeładowanie. To ta sama ścieżka, przez którą testy Roslyn trwają po 3–9 s.
- Zmiana: trzymać stan między turami i zrobić z `BeginTurn` tanią rewalidację: porównać znaczniki czasu plików wejściowych builda i zestaw plików `.cs`,
  przeładować tylko gdy zmieniło się wejście builda, a dla zmienionych dokumentów wołać `WithDocumentText`. Minimalny pierwszy krok: nie usuwać stanu, gdy jest czysty.
- Ryzyko: średnie. Potrzebne jest wiarygodne wykrywanie zmian na dysku (użytkownik edytuje pliki między turami). Obecny projekt („workspace na turę”) jest świadomie prosty, więc to zmiana projektowa.
- Pewność: wysoka co do zachowania, średnia co do zysku.

### `Invalidate()` działa na zasadzie wszystko albo nic i wyzwala go większość komend shell (wysoki)
- Gdzie: `RoslynWorkspaceService.cs:76`, `:118-124`; wyzwalacze w `Ass.Cli/Adapters/WorkspaceInvalidator.cs:29-38` i `Ass.Cli/Adapters/ShellMutationClassifier.cs:26`, `:32`.
- Problem: każda komenda zawierająca `|`, `&&`, `;`, `>` lub `&` jest uznawana za zmieniającą (np. `dotnet test 2>&1 | tail`), podobnie `apply_format_code`,
  `nuget_add` i migracje EF. Każda kosztuje pełne przeładowanie przy następnym narzędziu Roslyn. To jest komunikat „workspace will be reloaded on next use”.
- Zmiana: to samo odświeżanie przyrostowe co wyżej, uruchamiane przy następnym użyciu. Osobno: przepuszczać przez klasyfikator `2>&1` i potoki do programów tylko do odczytu (`tail`, `head`, `grep`, `wc`).
- Ryzyko: średnie. Przeoczona zmiana oznacza nieaktualne wyniki semantyczne.
- Pewność: wysoka.

### Przeładowanie po unieważnieniu jest leniwe, więc blokuje następne narzędzie zamiast biec w czasie pracy modelu (średni/wysoki)
- Gdzie: `RoslynWorkspaceService.cs:76` (`Invalidate` tylko ustawia flagę), `Prefetch` w `:57-74`.
- Zmiana: niech `WorkspaceInvalidator.OnToolCompleted` woła `Prefetch(WholeSolution)` po `Invalidate()`, z krótkim debounce.
- Ryzyko: niskie. `Prefetch` już toleruje powtórne wywołania.
- Pewność: wysoka.

### Pozostałe
- **Nieudane ładowanie solucji wyrzuca już załadowany workspace projektu (średni):** `RoslynWorkspaceService.cs:128-133`. Stary stan jest usuwany, zanim wiadomo, że nowy się załadował. Dotyczy repo bez `.sln/.slnx`.
- **Zmiana nazwy pliku przez refaktoryzację wymusza pełne przeładowanie (średni):** `Ass.Infrastructure.Refactoring/Internal/ChangeApplier.cs:76-79`. Wystarczy `NotifyFileRenamed`.
- **Hierarchia wywołań robi nieograniczone przeszukiwania całej solucji dla wyjścia z limitem 150 (wysoki dla tego narzędzia):**
  `Ass.Infrastructure.Roslyn/Navigation/RoslynCodeNavigation.Extended.cs:92-129`. `Add` przestaje zapisywać, ale nie przestaje szukać. Przerwać ekspansję po osiągnięciu limitu.
- **Code fix liczy wszystkie diagnostyki całego projektu, żeby znaleźć jedną w jednej linii (średni/wysoki dla tego narzędzia):**
  `Ass.Infrastructure.Refactoring/Internal/CodeFixes.cs:23-39`. Użyć diagnostyk modelu semantycznego dla zakresu linii, z pełnym przebiegiem jako zapasem.
- **Weryfikacja generatorów wiąże cały projekt dwa razy (średni):** `Internal/GeneratorSupport.cs:40-49`, `Internal/FileRefactorings.cs:356-373`. Diagnostyki „przed” liczyć tylko, gdy „po” ma błędy.
- **Rozwiązywanie nazw kwalifikowanych kompiluje każdy projekt przy pudle (średni):** `Ass.Infrastructure.Roslyn/Navigation/SymbolResolver.cs:58-70`,
  `Ass.Infrastructure.Refactoring/Internal/SymbolResolver.cs:35-50`. Najpierw zajrzeć do indeksu deklaracji.
- **Diff w refaktoryzacjach ma kwadratową tablicę LCS (średni):** `Internal/UnifiedDiff.cs:8`, `:81-91`. Roslyn może podać dokładne zmiany przez `GetTextChangesAsync`.
- **`repo_map` trzyma starą solucję przy życiu i przebudowuje się w całości po każdej edycji (średni):** `Navigation/RoslynRepoMap.cs:21-34`, `:44-57`. Klucz jako `WeakReference`, cache na dokument.
- **Diagnostyki całej solucji idą projekt po projekcie (średni):** `Diagnostics/RoslynDiagnosticsService.cs:31`, `:72-98`. Projekty wielocelowe są analizowane raz na TFM.
- **Jedna bramka serializuje wszystkie narzędzia Roslyn na cały czas ich trwania (niski/średni):** `RoslynWorkspaceService.cs:24`, `:41-55`. Ma znaczenie tylko przy współbieżnych wywołaniach narzędzi.

### Błędy zauważone przy okazji
1. **`NotifyFileWritten` nic nie zapisuje, gdy stan jest pusty** (`RoslynWorkspaceService.cs:86-91`), także w oknie trwającego prefetchu. Edycja z tego okna nie trafia do nakładki.
2. **`dotnet build` i `dotnet test` są klasyfikowane jako niezmieniające** (`Ass.Cli/Adapters/ShellMutationClassifier.cs:21-24`), choć robią restore. Workspace załadowany
   przed restore (brak assets, nierozwiązane referencje) nie jest przeładowywany po buildzie, który to naprawia.
3. **`AddProjectAsync` przebudowuje solucję z bieżącego stanu i nakładki** (`RoslynWorkspaceService.cs:227-235`); heurystyka katalogów może wybrać inny projekt-właściciela niż wcześniej.

### Sprawdzone i bez uwag
`GetOutlineAsync` (sama składnia, bez kompilacji), `FindSymbolsAsync`, `FindReferencesAsync`, diagnostyki pliku (jeden model semantyczny), `NotifyFileWritten`
dla zwykłych zapisów `.cs` (przyrostowo, bez przeładowania), `Prefetch` (single-flight), `PreviewStore` (32 wpisy, TTL 30 min), `ChangeApplier`, `Renamer` i `ChangeSignature`.

## evals/Ass.Evals

- **Przebiegi są ściśle sekwencyjne i każdy startuje z nieprzywróconego, niezbudowanego fixture'a (średni dla czasu evali):** `evals/Ass.Evals/Program.cs:47-55`,
  `Workspace.cs:8`, `:11-21`, `AgentEvalRunner.cs:45`, `:69`. Każdy przebieg płaci pełny restore i zimny build w komendach sukcesu, powtarzane po każdej turze.
  Workspace agenta otwiera się na fixture bez `obj/project.assets.json`, więc pierwsze ładowanie ma najpewniej nierozwiązane referencje (nie uruchamiano).
- Zmiana: `--parallel N` z ograniczoną współbieżnością, restore fixture'a raz przed utworzeniem agenta, `--no-build` w `dotnet run` po `dotnet build`.
- Ryzyko: równoległe przebiegi dzielą limity API i procesor, co zniekształci `WallSeconds`.

## Ass.Infrastructure.Environment, Git i Persistence

### `grep` jest jednowątkowy, czyta każdy plik w całości i uruchamia interpretowany regex na każdej linii (wysoki)
- Gdzie: `Ass.Infrastructure.Environment/Files/FileSystemService.cs:227`, `:240-272`, `:250-257`.
- Problem: regex użytkownika jest budowany bez `RegexOptions.Compiled`. Każdy plik do 10 MB jest czytany w całości przed sprawdzeniem binarności, które patrzy
  tylko na pierwsze 8000 bajtów, więc 9 MB plik binarny jest czytany i wyrzucany. Każdy plik tekstowy jest dekodowany, a `Split('\n')` alokuje napis na linię.
  `grep` to jedno z najczęstszych narzędzi agenta, a koszt rośnie liniowo z rozmiarem repo.
- Zmiana: najpierw przeczytać 8 KB i sprawdzić binarność, zbudować regex z `Compiled`, iterować linie jako spany (napis tylko dla trafień). Opcjonalnie `Parallel.ForEach` z zachowaniem kolejności.
- Ryzyko: niskie dla trzech pierwszych zmian, średnie dla równoległości.
- Pewność: wysoka.

### Każdy `glob` i `grep` przechodzi drzewo od nowa i parsuje każdy `.gitignore` (wysoki)
- Gdzie: `Ass.Infrastructure.Environment/Files/WorkspaceWalker.cs:12`, `:23`, `:27`, `:33`, `:45-55`; `Files/GitIgnore.cs:31`, `:44-53`; `Files/GlobPattern.cs:46-47`.
- Problem: nic nie jest buforowane między wywołaniami. Każdy wpis jest dopasowywany do każdej reguły każdego nadrzędnego pliku ignore (ostatnie dopasowanie
  wygrywa, więc nie ma wczesnego wyjścia), interpretowanymi regexami. Typowy `.gitignore` z Visual Studio ma kilkaset reguł. `e.LinkTarget` jest czytane dla
  każdego wpisu. `GlobAsync` zawsze idzie od korzenia, nawet dla wzorca z dosłownym prefiksem katalogu.
- Zmiana: klasyfikować reguły przy parsowaniu (dosłowna nazwa jako porównanie napisów, `*.ext` jako `EndsWith`, regex tylko dla złożonych), buforować sparsowane
  `GitIgnore` z walidacją po czasie modyfikacji, sprawdzać atrybut `ReparsePoint` zamiast `LinkTarget`, zaczynać przejście od najdłuższego dosłownego prefiksu.
- Ryzyko: średnie. Szybkie ścieżki muszą zachować semantykę gitignore (kotwiczenie, negacja).
- Pewność: wysoka co do struktury, średnia co do kosztu `LinkTarget`.

### Checkpoint na turę uruchamia 7 procesów git i hashuje od nowa nieśledzone pliki (wysoki)
- Gdzie: `Ass.Infrastructure.Git/CheckpointService.cs:19-36`, `:165-183`; `AssStateExclude.cs:13-37`; `GitCli.cs:72-79`.
- Problem: siedem procesów na checkpoint, z czego dwa (`rev-parse` dla ścieżek) zwracają wartości niezmienne w czasie życia procesu. Tymczasowy indeks jest
  kopiowany z prawdziwego i usuwany, więc pliki spoza indeksu użytkownika nie mają cache statów i `git add -A` hashuje je przy każdym checkpoincie. Commit i ref
  powstają nawet, gdy drzewo jest identyczne z poprzednim. Nigdzie nie ma przycinania: `refs/ass/checkpoints/*` rośnie o jeden ref na turę bez końca.
- Zmiana: buforować katalog git i flagę „exclude zapewnione” (minus 2 procesy), trzymać trwały indeks checkpointów, pomijać commit przy niezmienionym drzewie, dodać retencję.
- Ryzyko: niskie dla cache i pomijania, średnie dla trwałego indeksu. Retencja wymaga decyzji produktowej o historii `/undo`.
- Pewność: wysoka co do liczby procesów i wzrostu refów.

### Sesja jest w całości serializowana i przepisywana co turę, podwójnie zakodowana (średni)
- Gdzie: `Ass.Infrastructure.Persistence/SessionStore.cs:28`, `:69-81`, `:92-102`; wywołanie w `Ass.Agent/Runtime/AgentRunner.cs:363-367`.
- Problem: JSON sesji jest osadzany jako napis w kopercie (każdy cudzysłów i ukośnik escapowany), co daje około trzech pełnych kopii transkryptu w pamięci na turę.
  Listowanie sesji czyta i deserializuje każdy plik w całości tylko po to, żeby zwrócić metadane.
- Zmiana: pisać przez `Utf8JsonWriter` prosto do strumienia z sesją jako surową wartością JSON; przy odczycie akceptować obie postaci. Dla listowania mały plik `<id>.meta.json`.
- Ryzyko: średnie (zmiana formatu pliku, potrzebna zgodność wsteczna). Sam plik meta to niskie ryzyko.
- Pewność: wysoka.

### Magazyn wniosków czyta i parsuje każdy plik przy każdej operacji (średni)
- Gdzie: `Ass.Infrastructure.Persistence/LessonStore.cs:210-233`, `:44-77`, `:139-156`; `CompositeLessonStore.cs:35-56`, `:91-125`.
- Problem: brak cache. Każde wyszukanie robi `Directory.GetFiles` i czyta każdy plik, a `Score` od nowa normalizuje i tokenizuje każdy wniosek. Ze skonfigurowanym
  katalogiem wspólnym katalog lokalny jest ładowany dwa razy. Wygaszone pliki nigdy nie są usuwane i nadal są czytane.
- **Efekt uboczny:** `.ass/lessons` nie jest w `AssStateExclude` (są tam tylko sesje i pamięć), więc każde przypomnienie modyfikuje pliki przeznaczone do gita.
  Brudzi to `git status` i daje następnemu checkpointowi zmienione pliki do hashowania.
- Zmiana: cache sparsowanych wniosków z gotowymi zbiorami tokenów, walidowany po czasie modyfikacji. Liczniki użycia (`hits`, `last_used`) przenieść do jednego
  pliku pobocznego w wykluczonej ścieżce, zapisywanego raz na wywołanie.
- Ryzyko: średnie. Plik poboczny zmienia format na dysku i to, co czytają `/learn prune` i statystyki.
- Pewność: wysoka co do wzorca I/O.

### Pozostałe
- **Wyszukiwanie w bazie wiedzy czyta i normalizuje Unicode w każdym pliku przy każdym zapytaniu (średni):** `Ass.Infrastructure.Environment/Knowledge/KnowledgeBaseService.cs:105-177`, `:223-233`.
  Szybka ścieżka ASCII w `Fold` i leniwe liczenie sekcji to niskie ryzyko.
- **Plik ustawień czytany, parsowany dwukrotnie i wiązany przy każdym `LoadAsync` (niski/średni):** `Ass.Infrastructure.Persistence/SettingsProvider.cs:39-91`. Cache po czasie
  modyfikacji i rozmiarze zachowuje „zmiany widoczne od razu”. To samo znalezisko zgłosili niezależnie recenzenci trzech warstw.
- **Diff plików ma pełną tablicę LCS i jest liczony dwa razy na zatwierdzoną edycję (niski/średni):** `Ass.Infrastructure.Environment/Files/UnifiedDiff.cs:9`, `:88-98`;
  `FileSystemService.cs:173-191`. Podgląd i zastosowanie liczą to samo osobno.
- **Odczyt pliku robi kilka pełnych przejść i kopii (niski):** `FileSystemService.cs:38-39`, `:65-71`.
- **`ProjectService` parsuje te same `Directory.Build.props` dla każdego projektu (niski/średni):** `Ass.Infrastructure.Environment/Project/ProjectService.cs:96-118`.
- **`WorkspaceRoot.Resolve` kanonikalizuje od korzenia systemu plików przy każdym wywołaniu (niski):** `Workspace/WorkspaceRoot.cs:79-125`. Kod wrażliwy na bezpieczeństwo, zmieniać tylko z testami ucieczki przez symlinki.
- **Git: zbędne procesy, brak timeoutu, nieograniczone buforowanie wyjścia (niski):** `Ass.Infrastructure.Git/GitService.cs:109-174`, `GitCli.cs:19-68`. Zawieszony git trzyma `GitGate` i blokuje checkpoint.
- **`CommandPolicy` buduje regexy wildcardów przy każdej ocenie (niski):** `Ass.Infrastructure.Environment/Commands/CommandPolicy.cs:242-249`.

### Błędy zauważone przy okazji
1. **`grep` zostawia BOM UTF-8 na początku pierwszej linii** (`FileSystemService.cs:255`), więc wzorzec z `^` nigdy nie trafia w pierwszą linię pliku z BOM. To samo w `KnowledgeBaseService.cs:142`.
2. **`ApplyEditAsync` zapisuje plik projektu w miejscu** (`Project/ProjectService.cs:355`), inaczej niż wszystkie inne zapisy (plik tymczasowy plus przeniesienie). Przerwanie w trakcie może zostawić ucięty `.csproj`.

### Sprawdzone i bez uwag
`ShellRunner` (limity wyjścia, timeout, zabijanie grupy procesów), `ShellCommandParser`, `StatusParser`, `SecretScanner`, `GitGate`, `WriteAtomicAsync`,
`ProjectMemory` (64 KB, przy tworzeniu agenta), `OpenSpecService`, `SkillSetHasher`, rejestracje DI.

## Ass.Cli (UI, pętla czatu, start)

### Strumieniowany tekst jest wypisywany na konsolę znak po znaku (wysoki)
- Gdzie: `Ass.Cli/Ui/StreamingRenderer.cs:104-112` (`Append`), `:136-208` (`Flush`).
- Problem: `Append` iteruje po znakach i dla zwykłego tekstu woła `Flush()` po każdym z nich (linia 111). Każdy `Flush` robi `_line.ToString()` na całej
  bieżącej linii (kwadratowo względem długości linii, a akapity modelu to często jedna długa linia), alokuje nowy `StringBuilder` i wykonuje jeden
  `_console.Write` z jednym znakiem. Każdy zapis Spectre to pełny przebieg renderowania i flush na stdout, więc token z 4 znaków kosztuje 4 zapisy zamiast 1.
  Dzieje się to pod blokadą `ConsoleGate`, dla każdego znaku każdej odpowiedzi.
- Zmiana: zostawić maszynę stanów na znak, ale wołać `Flush()` raz na deltę, na końcu `Append` i przed `EndLine`. Ogon śledzić indeksem zamiast `ToString()`.
- Ryzyko: mała zmiana (około 10 linii). Przypadki wstrzymania (`*` na końcu, częściowy link) trzeba sprawdzić testami renderera, bo granice wyjścia przesuwają się ze znaku na deltę.
- Pewność: wysoka co do ścieżki kodu, średnia co do kosztu pojedynczego zapisu w Spectre.

### Edytor linii przerysowuje całą linię dwa razy na klawisz (średni)
- Gdzie: `Ass.Cli/Ui/LineEditor.cs:117-130` (`Redraw`), `:132-150` (`DrawMenu`).
- Problem: każdy klawisz wypisuje prompt i cały bufor dwukrotnie, co najmniej 7 osobnymi zapisami na `Console.Out` (każdy to wywołanie systemowe), robi trzy
  kopie bufora i woła `Completer`, także przy samym ruchu kursora. Dla krótkich linii to bez znaczenia, ale wklejenie N znaków wysyła do terminala O(N²) znaków,
  a wklejanie dużego promptu to częsty przypadek.
- Zmiana: szybka ścieżka dla znaku dopisanego na końcu bez menu (wypisać tylko ten znak), w pozostałych przypadkach jeden złożony zapis, `Completer` tylko
  gdy tekst się zmienił i zaczyna się od `/`. Opcjonalnie opróżniać oczekujące klawisze przed przerysowaniem.
- Ryzyko: niskie do średniego. Testy sprawdzające dokładne sekwencje wyjścia trzeba będzie zaktualizować.
- Pewność: wysoka.

### Host ładuje domyślną konfigurację z workspace użytkownika z przeładowaniem przy zmianie (średni)
- Gdzie: `Ass.Cli/Program.cs:37`.
- Problem: `Host.CreateApplicationBuilder` z `ContentRootPath = root` i `DisableDefaults = false` ładuje `appsettings.json` z edytowanego projektu użytkownika
  (nie z katalogu Assa) z `reloadOnChange: true`. To stawia obserwatora plików na korzeniu workspace; na Linuksie rekurencyjny `FileSystemWatcher` rejestruje
  inotify na każdy podkatalog, łącznie z `bin`, `obj` i `node_modules`. W `src` nie ma użycia `IConfiguration`; Ass czyta ustawienia przez `SettingsProvider`.
- Zmiana: ustawić `hostBuilder:reloadConfigOnChange=false` albo `DisableDefaults = true` i dodać tylko to, co potrzebne.
- Ryzyko: niskie. Sprawdzić, że `builder.Environment.IsDevelopment()` (linia 38) nadal działa zgodnie z zamiarem.
- Pewność: średnia (zachowanie domyślnego buildera znane z dokumentacji, koszt obserwatora niezmierzony).

### Pozostałe
- **Ustawienia czytane przy każdym prompcie i co najmniej sześć razy przed pierwszym (średni na starcie):** `Ass.Cli/Adapters/ChatLoop.cs:62`, `Startup/StartupCoordinator.cs:29`,
  `Adapters/SessionHost.cs:58`, `:127`. Trzy fabryki DI blokują przez `.GetAwaiter().GetResult()`. Cache w `SettingsProvider` naprawia wszystkich wywołujących.
- **Bloki kodu wypisywane token po tokenie (średni):** `Ui/StreamingRenderer.cs:358-369`. Typowa linia kodu to 20–40 zapisów Spectre. Zbudować jeden `Paragraph` na linię.
- **Argumenty i wyniki narzędzi kopiowane w całości dla podsumowań 60–300 znaków (średni/niski):** `Adapters/ToolArguments.cs:15-16`, `Adapters/SessionJournal.cs:98`, `:175-182`,
  `Adapters/WorkspaceInvalidator.cs:19`, `:50`. Najpierw obcinać, potem normalizować. `WorkspaceInvalidator._args` trzyma pełne argumenty wywołań, które się nie zakończyły, do końca procesu.
- **OpenTelemetry rejestrowane zawsze, także bez eksportera (niski/średni):** `Hosting/Telemetry.cs:18-22`. Wyjść wcześnie, gdy `OTEL_EXPORTER_OTLP_ENDPOINT` nie jest ustawione.
- **Duże diffy dzielone i łączone kilka razy; `/commit` uruchamia trzy procesy git po kolei (niski):** `Ui/Commands/ExtraCommands.cs:130-170`, `Ui/DiffRenderer.cs:28`, `Ui/ApprovalPrompt.cs:27`, `:45`.
- **Regexy w `StreamingRenderer` interpretowane i budowane przy ładowaniu typu (niski):** `Ui/StreamingRenderer.cs:54-76`. Zamienić na `[GeneratedRegex]`.
- **Niezamknięty `[` wstrzymuje resztę linii (niski, ale widoczny jako zacięcie):** `Ui/StreamingRenderer.cs:184-194`. Ograniczyć wstrzymanie do około 80 znaków.
- **Kroki startu biegną po kolei (niski):** `Startup/StartupCoordinator.cs:40-41`. `Prefetch` rusza dopiero po `EnsureGitAsync`, które może czekać na pytanie o `git init`.
- **Sink redagujący logi przebudowuje każde zdarzenie (niski):** `Hosting/SecretRedaction.cs:33-43`. Wolumen logów jest mały, zmieniać tylko gdy wzrośnie.
- **`/learn` czyta ponownie wnioski, które już załadował (niski):** `Ui/Commands/LearnCommand.cs:81-84`, `:29-34`.

### Błędy zauważone przy okazji
1. **Osierocony wątek czytający klawisze po anulowaniu** (`Adapters/ConsoleLineReader.cs:40-52`). Gdy token zostaje anulowany, `ReadAsync` zwraca null, ale wątek zostaje
   zablokowany w `Console.ReadKey`. `/commit` i `/learn` przekazują token tury, który Ctrl+C anuluje, więc następny prompt uruchamia drugi odczyt i dwa wątki konkurują o klawisze.
2. **Długie linie wejścia przerysowują się źle** (`Ui/LineEditor.cs:117-130`). `Redraw` używa `\r` i zakłada, że prompt z buforem mieszczą się w jednym wierszu (wniosek z kodu, nie uruchamiano).
3. **Argumenty narzędzi zostają w pamięci po anulowanych turach** (`Adapters/WorkspaceInvalidator.cs:17-24`).

### Sprawdzone i bez uwag
`ConsoleGate` (spinner nie blokuje strumienia, pomija klatkę), spinner (10 Hz, jeden timer), `SessionUsage`, wzrost `SessionJournal` (limit 60 tys. znaków), `StatusBar.Render`
(tylko przy prompcie), plik historii (500 wpisów), `SlashCommandRegistry`, kompozycja DI (same singletony), konfiguracja Serilog.

