# Agent kodujący w C# — specyfikacja wymagań

Status: wersja robocza po analizie (2026-12-16). Punkty oznaczone **[DO WERYFIKACJI]** wymagają sprawdzenia na zainstalowanych pakietach. Tam, gdzie implementacja odbiega od zapisanej decyzji, tekst decyzji zostaje, a różnicę opisuje nota „(stan 2026-12-21: …)”.

## 1. Cel i zakres

Interaktywny asystent programisty w stylu Claude Code, działający w terminalu na lokalnym solution C#/.NET.

- Zakres językowy: wyłącznie C# / .NET (`.sln`, `.slnx`, `.csproj`). Inne języki poza zakresem.
- Dostawca LLM za abstrakcją `IChatClient` (Microsoft.Extensions.AI); dostarczany jest jeden: endpoint zgodny z OpenAI (patrz sekcja 10, 2026-12-16).
- Rdzeń agenta: Microsoft Agent Framework (MAF) i `chatClient.AsHarnessAgent()`.

## 2. Stos technologiczny

| Obszar | Wybór |
|---|---|
| Analiza i modyfikacja kodu | Roslyn (`MSBuildWorkspace`, MSBuildLocator) (stan 2026-12-21: `Microsoft.CodeAnalysis.CSharp.Workspaces` i `Microsoft.CodeAnalysis.Workspaces.MSBuild` 5.13.0, `Microsoft.Build.Locator` 1.11.2) |
| Agent | MAF, pakiet `Microsoft.Agents.AI.Harness` (wersja **[DO WERYFIKACJI]**) (stan 2026-12-21: zweryfikowane, w `Ass.Agent.csproj` jest 1.29.0) |
| Abstrakcja LLM | `Microsoft.Extensions.AI` (`IChatClient`) (stan 2026-12-21: `Microsoft.Extensions.AI` i `Microsoft.Extensions.AI.OpenAI` 11.1.0) |
| CQRS / mediacja | Source generator Mediator (zakładana biblioteka `martinothamar/Mediator`) (stan 2026-12-21: potwierdzone, `Mediator.Abstractions` i `Mediator.SourceGenerator` 3.0.2) |
| DI | `Microsoft.Extensions.DependencyInjection` / Generic Host (stan 2026-12-21: `Microsoft.Extensions.Hosting` 11.0.1) |
| UI | Spectre.Console, tryb liniowy ze strumieniowaniem (stan 2026-12-21: `Spectre.Console` 0.57.2) |
| Telemetria i logi | OpenTelemetry, Serilog (strukturalne logi) (stan 2026-12-21: pakiety OpenTelemetry 1.22.0, `Serilog.Extensions.Hosting` 11.0.1, `Serilog.Sinks.File` 8.0.0) |
| Platformy | Linux, Windows, macOS (stan 2026-12-21: budowane i testowane tylko na Linuksie, patrz sekcja 9) |

## 3. Wymagania funkcjonalne

### 3.1 Harness MAF (`AsHarnessAgent`)

Fakty z dokumentacji ([concepts](https://learn.microsoft.com/en-us/agent-framework/concepts/harness), [get-started](https://learn.microsoft.com/en-us/agent-framework/get-started/harness)):

- `AIAgent agent = chatClient.AsHarnessAgent(new HarnessAgentOptions { ... });` jest skrótem dla `new HarnessAgent(chatClient, options)`.
- Stan (todo, tryb, pamięć plikowa, zatwierdzenia) żyje w `AgentSession`, tworzonej przez `agent.CreateSessionAsync()`. Odpowiedzi: `agent.RunStreamingAsync(input, session)`.
- Opcje: `Name`, `HarnessInstructions`, `ChatOptions` (Instructions, Tools), `MaxContextWindowTokens` + `MaxOutputTokens` (włączają domyślne kompaktowanie), `CompactionStrategy`, `ChatHistoryProvider`, `AIContextProviders`, `AgentModeProviderOptions`, `ToolApprovalAgentOptions` (`AutoApprovalRules`), `FileAccessStore`, `BackgroundAgents`, `LoopEvaluators`.
- Flagi wyłączające: `DisableTodoProvider`, `DisableAgentModeProvider`, `DisableFileMemory`, `DisableAgentSkillsProvider`, `DisableWebSearch`, `DisableToolAutoApproval`, `DisableOpenTelemetry`, `DisableCompaction` i dwie flagi dotyczące bindowania odpowiedzi zatwierdzeń.

Decyzje dla projektu:

- **FR-H1.** Włączone: todo, tryby plan/execute (domyślnie plan), pamięć plikowa, kompaktowanie (obowiązkowo ustawić `MaxContextWindowTokens` i `MaxOutputTokens` zależnie od modelu), OpenTelemetry. (stan 2026-12-21: kompaktowanie harnessa jest wyłączone, `DisableCompaction = true` przy domyślnym `AgentFeatureOptions.EnableCompaction = false`; zastępuje je własne `/compact` z propozycją po przekroczeniu `Ass:CompactionThresholdPercent` oraz przycinanie starych wyników narzędzi `Ass:HistoryPruning`; patrz sekcja 10.)
- **FR-H2.** Wyłączone w MVP: web search (`DisableWebSearch`), background agents, loop evaluators. Agent Skills **włączone**, w tym skille z katalogu projektu (decyzja). Skille z repo to wejście niezaufane, więc:
  - **FR-H2a.** Źródło skilli ustawiamy jawnie przez `AgentSkillsSource` (katalog użytkownika plus katalog projektu). Nie polegamy na domyślnym odkrywaniu z bieżącego katalogu roboczego.
  - **FR-H2b.** Skille z projektu wymagają jednorazowej zgody użytkownika dla danego katalogu/zestawu (trust prompt z listą nazw skilli). Decyzja jest zapamiętywana w jedynym pliku konfiguracji `appsettings.json` obok programu (klucz `Ass:TrustedSkillSets`; plik leży poza repozytorium, więc sklonowany projekt nie może sam siebie zaufać; zaufanie nigdy nie jest czytane z `.ass/` projektu), a zmiana zawartości skilla (hash) unieważnia zaufanie.
  - **FR-H2c.** Ładowanie plików skilli podlega SEC-1 (tylko w katalogu solution), a narzędzia i polecenia, które skill uruchamia, podlegają zatwierdzaniu z FR-A1 oraz listom z SEC-2. Skill nie może rozszerzyć własnych uprawnień.
- **FR-H3.** Własne narzędzia plikowe i shellowe są rejestrowane przez `ChatOptions.Tools`. Czy harness ma wbudowany shell i dostęp do plików dla C#, jest **[DO WERYFIKACJI]**. Dokumentacja opisuje shell tylko jako osobny pakiet, a `FileAccessStore` jako opt-in. (stan 2026-12-21: rozstrzygnięte w sekcji 8: harness nie ma własnych narzędzi shell ani plikowych; projekt używa wyłącznie własnych, pakiet `Microsoft.Agents.AI.Tools.Shell` nie jest referencjonowany, `FileAccessStore` nie jest ustawiany.)

### 3.2 Narzędzia Roslyn

- **FR-R1 Nawigacja semantyczna:** find references, go to definition, symbole typów i członków, hierarchia dziedziczenia, outline pliku.
- **FR-R2 Diagnostyka:** błędy i ostrzeżenia kompilatora oraz analizatorów bez pełnego `dotnet build`.
- **FR-R3 Refaktoryzacje:** rename symbolu, extract method, zmiana sygnatury, organize usings, code fixes z analizatorów. Każda refaktoryzacja działa w dwóch krokach (patrz FR-R5).
- **FR-R5 Podział preview/apply (decyzja).** `ApprovalRequiredAIFunction` pyta o zgodę przed wykonaniem narzędzia, a diff refaktoryzacji istnieje dopiero po obliczeniu zmian. Dlatego:
  - narzędzie **preview** (bez zgody, tylko odczyt) oblicza zmiany Roslyn, zapisuje je pod identyfikatorem w pamięci procesu (ograniczona liczba wpisów, wygasają po 30 minutach; podgląd przeżywa granicę tury, żeby użytkownik mógł go zatwierdzić w następnej) i zwraca diff oraz identyfikator,
  - narzędzie **apply** (z zatwierdzaniem) przyjmuje identyfikator, a TUI pokazuje zapisany diff w prompcie. Zapis na dysk następuje dopiero po zgodzie.
  - Apply odrzuca identyfikator, jeśli stan plików zmienił się po podglądzie (walidacja odcisku plików objętych zmianą).
  - Ten sam wzorzec posłuży później do zbiorczego changesetu (FR-A5).
  - (stan 2026-12-21: limity różnią się między magazynami: refaktoryzacje i edycje składniowe 32 wpisy i 30 minut (`PreviewStore`), formatowanie 16 wpisów i 30 minut (`FormatPreviewStore`), edycje plików projektu 32 wpisy bez limitu czasu (`ProjectService`). Początek tury usuwa tylko wygasłe podglądy. Nowa rozmowa (`/clear`, `/resume`, `/compact`, zmiana modelu) czyści magazyny refaktoryzacji i formatowania oraz pamięć diffów do promptu zgody, ale nie podglądy edycji plików projektu. Kody odrzucenia: `refactoring.stale`, `project.stale`, `format.stale`.)
- **FR-R4 Edycja syntaktyczna:** modyfikacje przez drzewo składni (`SyntaxRewriter`) z zachowaniem formatowania.

### 3.3 Pozostałe narzędzia (MVP)

- **FR-T1 Pliki i wyszukiwanie:** read, write, edit, glob, grep, z poszanowaniem `.gitignore`.
- **FR-T2 Shell, build, test:** `dotnet build/test/run` i inne polecenia, z zatwierdzaniem, timeoutem i limitem outputu.
- **FR-T3 Git:** status, diff, commit, branch, worktree. (stan 2026-12-21: są narzędzia `git_status`, `git_diff`, `git_commit`, `git_create_branch`; narzędzia dla worktree nie ma.)
- Poza MVP: klient MCP, web search.

### 3.4 Sesje i pamięć

- **FR-S1.** Sesje trwałe. Serializacja przez `agent.SerializeSessionAsync(session)` i `DeserializeSessionAsync`. Zapis serializowanego stanu leży po stronie aplikacji (plik w katalogu danych projektu).
- **FR-S2.** Sesja jest związana z konfiguracją agenta i dostawcą. Przy zmianie modelu lub konfiguracji aplikacja musi wykryć niezgodność (np. wersja/hash konfiguracji w metadanych sesji) i ostrzec użytkownika zamiast wznawiać.
- **FR-S3.** Plik pamięci projektu w stylu CLAUDE.md (konwencje repo) ładowany do instrukcji agenta.
- **FR-S4.** Komenda `/resume` z wyborem sesji.

### 3.5 Zatwierdzanie zmian

- **FR-A1.** Źródłem prawdy jest tool approval z MAF: narzędzia zapisujące (edycja, zapis, shell, git zapisujący) są opakowane w `ApprovalRequiredAIFunction`.
- **FR-A2.** Aplikacja po każdym przebiegu sprawdza treść odpowiedzi pod kątem `ToolApprovalRequestContent`, pyta użytkownika i odsyła `requestContent.CreateResponse(true|false)` jako wiadomość użytkownika w tej samej sesji, aż do braku żądań.
- **FR-A3.** TUI renderuje diff przed zgodą (akceptuj / odrzuć / „nie pytaj ponownie”). Opcja „nie pytaj ponownie” mapuje się na standing rules w sesji (`ToolApprovalAgentOptions.AutoApprovalRules`). Uwaga z dokumentacji: reguły nie są związane z instancją narzędzia, więc narzędzie o tej samej nazwie może dopasować starą regułę. Nazwy narzędzi muszą być stabilne i unikalne, a reguły ograniczone do wąskich wzorców. Dla refaktoryzacji Roslyn diff w prompcie pochodzi z wyniku narzędzia preview (FR-R5).
- **FR-A4.** Allow/deny lista poleceń shell jest egzekwowana przez politykę z Application (pipeline behavior Mediatora) przed zgłoszeniem zgody. Polecenia z deny-listy są odrzucane bez pytania.
- **FR-A5 (decyzja).** Zgoda per wywołanie narzędzia, bez zbiorczego changesetu. Uciążliwość przy refaktoryzacjach wielu plików łagodzi „nie pytaj ponownie” w obrębie sesji. Zbiorczy changeset (Unit of Work) jest kandydatem na kolejną wersję. Port zapisu plików projektujemy tak, by dało się go dodać bez zmiany handlerów.

### 3.6 UI (Spectre.Console)

- **FR-U1.** Strumieniowanie tekstu modelu i statusu wywołań narzędzi.
- **FR-U2.** Kolorowy diff i prompt zatwierdzania (FR-A3).
- **FR-U3.** Render planu/todo i bieżącego trybu. Przełączanie trybów plan/execute.
- **FR-U4.** Slash commands: `/todos`, `/mode`, `/exit` (jak w przykładowej konsoli MAF), plus własne: `/clear`, `/resume`, `/model`, `/compact`, `/undo`. Historia wejścia. (stan 2026-12-21: pełna lista zarejestrowanych komend: `/help`, `/exit`, `/clear`, `/todos`, `/mode [plan|execute]`, `/resume [id]`, `/model [name]`, `/compact`, `/undo`, `/usage`, `/budget [reset]`, `/diff [staged|full]`, `/commit [message]`, `/memory [edit|add <text>]`, `/learn [list|show <id>|forget <id>|prune|share <id>]`; Tab uzupełnia nazwę komendy, Shift+Tab przełącza tryb.)
- Przykładowa konsola MAF (`Harness.Shared.Console`) jest samplem, nie komponentem frameworka. Traktujemy ją jako wzorzec, bez zależności od niej.

## 4. Architektura

Rozwiązanie z czterema warstwami (Clean Architecture):

- **Domain:** encje i obiekty wartości (changeset, checkpoint, polityka uprawnień), bez zależności zewnętrznych.
- **Application:** komendy i zapytania Mediatora oraz ich handlery, porty (`IWorkspaceService`, `IFileSystem`, `IShell`, `IGit`, `ICheckpointStore`, `ISessionStore`), pipeline behaviors (logowanie, walidacja, uprawnienia), `Result<T>`.
- **Infrastructure:** implementacje portów: Roslyn/MSBuild, system plików, shell, git, magazyn sesji, fabryka agenta MAF.
- **UI (host):** Generic Host, Spectre.Console, kompozycja DI.

Zasady:

- **AR-1.** Każde narzędzie agenta (`AIFunction`) jest cienkim adapterem, który wysyła komendę lub zapytanie przez Mediator. Logika siedzi w handlerach w Application.
- **AR-2.** Wzorce: Strategy i Decorator (polityka zgód, dekoratory narzędzi: logowanie, limity), Factory i Builder (budowa agenta, rejestracja narzędzi), Result pattern zamiast wyjątków w logice domenowej, Specification i Unit of Work (zmiany wielu plików z możliwością cofnięcia).
- **AR-3 (decyzja).** Użytkownik pracuje na **dużych solution**, więc koszt ładowania Roslyn (od kilkunastu sekund do minut, gigabajty pamięci) jest ryzykiem głównym. Zakres MVP dla `IWorkspaceService` (port ze strategią wymienną, Strategy):
  - **AR-3a. Workspace na turę agenta** (scoped lifetime w DI). Wywołania w jednej turze współdzielą załadowany stan, a po turze workspace jest zwalniany. Odświeżony stan jest gwarantowany per tura. (stan 2026-12-21: nie obowiązuje w tym brzmieniu. `RoslynWorkspaceService` jest singletonem i trzyma jeden workspace przez całą sesję, czyli dostarczona jest strategia z AR-3g. Gwarancja świeżości zostaje: na początku tury i po narzędziach mogących zmienić pliki stan jest sprawdzany z dyskiem. Nieużywany workspace jest zwalniany po 30 minutach, `RoslynWorkspaceOptions.IdleUnloadAfter`.)
  - **AR-3b. Ładowanie zawężone.** Narzędzia lokalne (outline, diagnostyka pliku) używają `OpenProjectAsync` dla projektu zawierającego plik, bez ładowania całego solution. Narzędzia wymagające całego grafu (rename, find references) ładują więcej.
  - **AR-3c. Grubsze narzędzia** (patrz FR-R5): mniej wywołań, więc mniej ładowań i tokenów.
  - **AR-3d. Prefetch.** Ładowanie workspace startuje w tle (przy starcie aplikacji i po unieważnieniu), równolegle z odpowiedzią modelu. (stan 2026-12-21: prefetch startuje też na początku każdej tury oraz 250 ms po narzędziu unieważniającym, `WorkspaceInvalidator.PrefetchDelay`.)
  - **AR-3e. Serializacja dostępu.** Harness może wywołać narzędzia równolegle, a `Workspace` i `Solution` nie mogą być modyfikowane współbieżnie. Dostęp jest serializowany w `IWorkspaceService` (np. semafor).
  - **AR-3f. Unieważnianie.** Zapisy z naszych narzędzi są nanoszone w pamięci (`Solution.WithDocumentText`) bez przeładowania. Zmiany `.csproj`, `.sln`, `Directory.Build.*` i `.editorconfig` powodują pełne przeładowanie. Uruchomienie shella lub gita unieważnia workspace, z wyjątkiem poleceń, które nie zmieniają plików źródłowych (lista do ustalenia przy implementacji). Build zmienia `obj/` i pliki generowane, więc przy `dotnet build` ponowne ładowanie nie jest wymagane, o ile nie zmieniono plików wejściowych (do weryfikacji). (stan 2026-12-21: „unieważnienie” oznacza teraz sprawdzenie z dyskiem, a nie przeładowanie. Zmienione `.cs` są czytane ponownie w miejscu, nowe i usunięte `.cs` są dodawane i usuwane przyrostowo w projektach z domyślnymi globami SDK. Pełne przeładowanie następuje po zmianie pliku wejściowego builda (`.csproj`, `.sln`, `.slnx`, `.props`, `.targets`, `.globalconfig`, `.projitems`, `Directory.Build.*`, `Directory.Packages.props`, `.editorconfig`, `global.json`, `project.assets.json`) albo gdy nie da się ustalić właściciela pliku. Lista poleceń niezmieniających źródeł jest ustalona w `ShellMutationClassifier`. `dotnet build/test` oraz narzędzia `build_project`, `run_tests`, `run_affected_tests`, `list_tests` powodują sprawdzenie z dyskiem z powodu niejawnego restore.)
  - **AR-3g. Droga rozwoju (poza MVP, planowana jako pierwsza optymalizacja po pomiarze).** Cache `Solution` między turami z walidacją odcisku plików (czas modyfikacji lub hash `.cs`, `.csproj`, `.sln`, `Directory.Build.*`, `.editorconfig`), bez `FileSystemWatcher`, aby zachować zgodność między platformami. `IWorkspaceService` projektujemy tak, by dodać tę strategię bez zmian w handlerach. (stan 2026-12-21: dostarczone. Odcisk to czas modyfikacji i długość pliku, a dla plików zmienionych tuż przed odczytem dodatkowo SHA-256, `WorkspaceSnapshot`. `FileSystemWatcher` nie jest używany.)
  - **AR-3h. Pomiar.** Benchmark `OpenSolutionAsync` i `OpenProjectAsync` na największym solution użytkownika (lub publicznym repo open source) wchodzi do pierwszych zadań implementacji. Wynik weryfikuje, czy AR-3a do AR-3f wystarczają. (stan 2026-12-21: benchmark istnieje, `tests/Ass.Infrastructure.Roslyn.Tests/LoadBenchmark.cs`, uruchamiany tylko ze zmienną `ASS_BENCH_SLN`; mierzy też koszt rewalidacji i pamięć. W repozytorium nie ma zapisanego wyniku pomiaru na dużym solution, punkt pozostaje otwarty.)
  - Obsługa MSBuildLocator na różnych platformach do zaprojektowania. (stan 2026-12-21: `MsBuildBootstrap` rejestruje domyślną instancję raz na proces przez `MSBuildLocator.RegisterDefaults()`; sprawdzone tylko na Linuksie.)
- **AR-4.** Zależności wskazują do środka. Application nie zna MAF ani Spectre.Console. Granica MAF leży w Infrastructure, a adaptery narzędzi w warstwie kompozycji.

## 5. Bezpieczeństwo

- **SEC-1.** Odczyt i zapis ograniczone do katalogu solution. Obsługa ścieżek względnych (`..`) i symlinków, kanonizacja ścieżek przed sprawdzeniem.
- **SEC-2.** Allow/deny lista poleceń shell, konfigurowalna.
- **SEC-3.** Timeout, limit rozmiaru outputu i anulowanie (Ctrl+C) dla procesów.
- **SEC-4 (decyzja).** Git jako warunek działania. Przed turą agent tworzy checkpoint w gicie (commit na ukrytym refie lub stash), a `/undo` cofa do niego. Gdy katalog solution nie jest repozytorium git, agent **przy starcie pyta użytkownika, czy utworzyć repo** (`git init`). Po zgodzie inicjalizuje repo (zgoda jak dla każdej operacji zapisującej, FR-A1) i tworzy początkowy commit bazowy, aby `/undo` miało punkt odniesienia. Po odmowie agent działa bez checkpointów i `/undo` (komenda zwraca jasny komunikat), a w TUI widoczne jest ostrzeżenie. Odmowę zapamiętujemy per katalog w pliku nadpisań użytkownika (`Ass:GitInitDeclinedRoots`, kanoniczne ścieżki; `OfferGitInit` jest wyliczane), żeby nie pytać przy każdym starcie (CFG-1). Szczegóły początkowego commitu (np. co z plikami spoza `.gitignore`, w tym potencjalnymi sekretami) do ustalenia przy implementacji. Własne snapshoty plików poza zakresem. (stan 2026-12-21: plik nadpisań użytkownika nie istnieje, odmowa trafia do `appsettings.json` obok programu, zgodnie z CFG-1. W konsoli nieinteraktywnej pytanie nie pada i nic nie jest zapamiętywane. Początkowy commit pomija pliki wyglądające na sekrety, dopisuje je do wykluczeń i wypisuje użytkownikowi; `/undo` ich nie obejmuje. Checkpoint powstaje raz na turę przed pierwszą zmianą, na `refs/ass/checkpoints/*`; zachowywanych jest 200 najnowszych, `GitOptions.CheckpointRetention`; checkpoint o drzewie równym najnowszemu nie jest zapisywany ponownie.)
- **SEC-5.** Klucze API oraz **wartości nagłówków `Ass:Headers`** (traktowane jak sekrety, rejestrowane w redakcji logów, nigdy w komunikatach błędów) nigdy w repozytorium (projekt nie jest już źródłem konfiguracji). Dozwolone w `appsettings.json` obok programu (poza repo) oraz ze zmiennych środowiskowych (w development zalecane `ASS_API_KEY`). Nie trafiają do logów ani telemetrii; program nigdy nie zapisuje `ApiKey` ani `Headers` (zapisy w czasie działania dotyczą tylko innych kluczy, tego samego pliku). `TrustedSkillSets` z `appsettings.json` lub środowiska, nigdy z projektu.

## 5a. Konfiguracja

- **CFG-1 (decyzja, zmieniona 2026-12-16).** Jest dokładnie **jeden plik konfiguracji**: standardowy `appsettings.json` **obok programu** (`AppContext.BaseDirectory`), czytany przez `Microsoft.Extensions.Configuration` (sekcja `Ass` bindowana do `AssSettings`). Plik użytkownika (`appsettings.user.json`) nie istnieje. Źródła od najniższego priorytetu: (1) `appsettings.json` (brak pliku = domyślne + wskazówki pierwszego uruchomienia), (2) zmienne środowiskowe z prefiksem `ASS_` i `__` jako separatorem sekcji (np. `ASS_Ass__Model`) oraz skróty klucza `OPENAI_API_KEY`, `ASS_API_KEY` (to nie plik). Nagłówki HTTP: `Ass:Headers` (np. `ASS_Ass__Headers__X-Tenant`). Zapisy w czasie działania (`/model`, odmowa `git init` jako `Ass:GitInitDeclinedRoots`, zaufane zestawy skilli `Ass:TrustedSkillSets`) idą do tego samego `appsettings.json`: zapis atomowy (plik tymczasowy + przeniesienie w tym samym katalogu), pozostałe klucze zachowane, jedno blokowane przejście zapisu, tryb Unix istniejącego pliku zachowany (restrykcyjny 0600 pozostaje, współdzielony nie jest zaostrzany). Program nigdy nie zapisuje `ApiKey` ani `Headers`. Gdy plik/katalog jest tylko do odczytu (np. dotnet tool), zmiana zostaje w pamięci bieżącego procesu, a użytkownik dostaje jedno jednoliniowe ostrzeżenie (ścieżka + powód, bez sekretów). Ustawienia są czytane ponownie przy każdym `LoadAsync`, więc zmiana jest od razu widoczna w bieżącym procesie. (stan 2026-12-21: `LoadAsync` sprawdza czas modyfikacji i rozmiar pliku, własne zapisy oraz zmienne `ASS_`, a plik czyta ponownie tylko po zmianie któregoś z nich; plik zmodyfikowany w ostatnich 2 sekundach jest czytany zawsze. Zmiana nadal jest widoczna od razu. Skróty `ASS_API_KEY` i `OPENAI_API_KEY` są czytane przy każdym wywołaniu, pierwszeństwo ma `ASS_API_KEY`. Wartość złego typu w pliku lub zmiennej powoduje ostrzeżenie w logu i powrót do wartości domyślnych dla wszystkich kluczy. Uszkodzony plik jest ignorowany przy odczycie, a zapis do niego jest odrzucany.) Przy `dotnet run` czytany jest plik z katalogu wyjściowego builda (kopiowany z `src/Ass.Cli/appsettings.json` przy przebudowie tylko jeśli źródło jest nowsze); w czasie developmentu zalecane `ASS_API_KEY`, by klucz nie trafił do śledzonego pliku. **Polityki projektowe zniesione:** plik `.ass/settings.json` nie jest już źródłem konfiguracji, a listy allow/deny poleceń są globalne.
- **CFG-2 (decyzja, zmieniona 2026-12-16).** Katalog `.ass/` w projekcie zostaje wyłącznie na sesje, pamięć i skille projektu, bez ustawień. Nazwa produktu jest roboczą nazwą projektu i zmiana wymaga tylko zmiany stałej. Klucze API nie mogą trafić do repozytorium, a `appsettings.json` obok programu nie jest w żadnym repo. Dane z `.ass/` nigdy nie są źródłem konfiguracji ani zaufania.
- **CFG-3 (decyzja).** `/model` zostaje w MVP (zapisuje wybór do `appsettings.json`, patrz CFG-1). Zmiana modelu w trakcie sesji musi przejść kontrolę zgodności z FR-S2: jeśli nowy model/dostawca czyni zapisany stan sesji niezgodnym, agent ostrzega i proponuje nową sesję zamiast cichego kontynuowania. Flagi CLI nie weszły do MVP.

## 6. Wymagania niefunkcjonalne

- **NFR-1.** Cross-platform: Linux, Windows, macOS (ścieżki, shell, MSBuild locator).
- **NFR-2.** Telemetria OpenTelemetry (wywołania modelu i narzędzi, tokeny) i strukturalne logi. Harness ma OpenTelemetry włączone domyślnie (`DisableOpenTelemetry`). Koszt jest otwartym punktem.
- **NFR-3.** Testy jednostkowe handlerów z fałszywym `IChatClient` i testy integracyjne Roslyn na przykładowych solution.
- **NFR-4.** Dystrybucja jako `dotnet tool`: poza MVP. (stan 2026-12-21: `Ass.Cli.csproj` ma `PackAsTool` i `ToolCommandName` `ass`, pakiet nie jest publikowany.)

## 7. Zakres MVP (propozycja)

Wchodzi: harness z todo/trybami/kompaktowaniem/skills, trwałe sesje, narzędzia plikowe, shell/build/test, git, Roslyn (nawigacja, diagnostyka, **refaktoryzacje FR-R3**), TUI (streaming, diff i zgody, plan/todo, slash commands), zabezpieczenia SEC-1 do SEC-4, konfiguracja JSON, telemetria i logi.

Edycja syntaktyczna (FR-R4) wchodzi do MVP razem z refaktoryzacjami (potwierdzone).

Odłożone: zbiorczy changeset, własne snapshoty bez gita, MCP, web search, dotnet tool.

## 8. Wyniki spike'a API harnessu (2026-12-16)

Jednorazowy projekt konsolowy (net10.0, SDK 10.0.403, usunięty z repozytorium po zakończeniu; dostępny w historii gita w commicie 792ddac). Sprawdzone refleksją na zainstalowanym pakiecie.

- **Pakiety:** `Microsoft.Agents.AI.Harness` **1.29.0** (stabilny, targety net10.0, net11.0, net472, netstandard2.0). Shell jest w osobnym pakiecie `Microsoft.Agents.AI.Tools.Shell` (**1.29.0-preview.261207.1**, prerelease).
- **Publiczne typy Harnessa:** tylko `HarnessAgent`, `HarnessAgentOptions` i `ChatClientHarnessExtensions`. Harness nie dostarcza własnych narzędzi shell ani plikowych. Narzędzia plikowe daje opcjonalny `FileAccessProvider`, a shell osobny pakiet.
- **Sygnatura:** `AsHarnessAgent(this IChatClient chatClient, HarnessAgentOptions options, ILoggerFactory loggerFactory, IServiceProvider services)`. Przyjmuje `ILoggerFactory` i `IServiceProvider`, więc integruje się z DI. Dokładną obecność domyślnych wartości parametrów trzeba sprawdzić przy implementacji.
- **`HarnessAgentOptions` (pełna lista):** `AgentModeProviderOptions`, `AgentSkillsSource`, `AIContextProviders`, `BackgroundAgents`, `BackgroundAgentsProviderOptions`, `ChatHistoryProvider`, `ChatOptions`, `CompactionStrategy`, `Description`, `FileAccessProviderOptions`, `FileAccessStore`, `FileMemoryStore`, `HarnessInstructions`, `Id`, `LoopAgentOptions`, `LoopEvaluators`, `MaxContextWindowTokens`, `MaximumIterationsPerRequest`, `MaxOutputTokens`, `Name`, `OpenTelemetrySourceName`, `ToolApprovalAgentOptions` oraz flagi `Disable*` (AgentModeProvider, AgentSkillsProvider, ApprovalNotRequiredFunctionBypassing, ApprovalResponseBinding, Compaction, FileMemory, OpenTelemetry, TodoProvider, ToolAutoApproval, WebSearch).
- **Pliki:** dostęp do plików jest opt-in (`FileAccessStore`). Domyślnie agent nie ma narzędzi plikowych. Własne narzędzia z FR-T1 są więc potrzebne i nie dublują wbudowanych. `FileAccessStore` (`AgentFileStore`) jest abstrakcją, którą można wskazać na własną implementację ograniczoną do katalogu solution (SEC-1), do oceny przy projektowaniu.
- **Skills (zmiana wymagania):** domyślnie provider odkrywa skille z plików w **bieżącym katalogu roboczym**. Dla agenta kodującego to ładowanie instrukcji z niezaufanego repo. Wymaganie FR-H2 zaostrzono (FR-H2a do FR-H2c): jawny `AgentSkillsSource`, zgoda użytkownika na skille z projektu, zamiast domyślnego odkrywania z cwd.
- **Zatwierdzanie:** `DisableToolAutoApproval` wyłącza tylko middleware „nie pytaj ponownie” i reguły. Wymóg zgody dla `ApprovalRequiredAIFunction` zostaje. Pasuje do FR-A1 do FR-A3.
- **Limit pętli narzędzi:** `MaximumIterationsPerRequest` ogranicza liczbę iteracji pętli wywołań funkcji na żądanie. Dodajemy do konfiguracji jako zabezpieczenie.
- **Nie zweryfikowane w spike'u:** zawartość i API pakietu Shell, zachowanie `AgentFileStore`, rzeczywisty przebieg serializacji sesji. Sprawdzamy na początku implementacji.

## 9. Otwarte punkty

Rozstrzygnięte: zbiorczy changeset (FR-A5), cykl życia workspace (AR-3), checkpointy i brak repo git (SEC-4), konfiguracja (CFG-1 do CFG-3), Agent Skills (FR-H2, FR-H2a do FR-H2c), Mediator (`martinothamar/Mediator`), zakres MVP z FR-R4 (sekcja 7), spike API harnessu (sekcja 8).

Do zrobienia na początku implementacji (stan każdego punktu na 2026-12-21, sprawdzony w kodzie):

1. **Pomiar ładowania Roslyn** (AR-3h): `OpenSolutionAsync` i `OpenProjectAsync` na największym solution użytkownika. Wynik weryfikuje AR-3a do AR-3f. **Otwarte:** benchmark istnieje (`LoadBenchmark`), ale w repozytorium nie ma wyniku pomiaru na dużym solution.
2. **Weryfikacja pakietu shell** `Microsoft.Agents.AI.Tools.Shell` (wersja preview): zawartość API, sposób zatwierdzania, ograniczenia. Decyzja, czy używamy go, czy własnego narzędzia shell (FR-T2, SEC-2, SEC-3). **Zamknięte:** używane jest własne narzędzie `run_shell` (`ShellRunner`, `CommandPolicy`), pakiet nie jest referencjonowany. Samego API pakietu nie badano.
3. **`AgentFileStore`**: czy da się podpiąć własną implementację ograniczoną do katalogu solution (SEC-1), czy FR-T1 realizujemy wyłącznie własnymi narzędziami. **Zamknięte:** FR-T1 realizują własne narzędzia; `FileAccessStore` nie jest ustawiany, a pamięć plikowa harnessa dostaje `FileSystemAgentFileStore` wskazujący na `.ass/memory`.
4. **Serializacja sesji** (FR-S1, FR-S2): rzeczywisty przebieg `SerializeSessionAsync`/`DeserializeSessionAsync` i wykrywanie niezgodności konfiguracji. **Zamknięte:** `SessionStore` zapisuje `.ass/sessions/<id>.json` i `<id>.meta.json`, a `/resume` porównuje dostawcę, model i hash konfiguracji (`SessionIncompatible`).
5. **Unieważnianie workspace po shellu i buildzie** (AR-3f): czy `dotnet build` wymaga przeładowania oraz które polecenia uznajemy za niezmieniające źródeł. **Zamknięte:** patrz nota przy AR-3f.
6. **Początkowy commit przy `git init`** (SEC-4): obsługa potencjalnych sekretów w katalogu (ostrzeżenie lub lista plików do zatwierdzenia). **Zamknięte:** pliki wyglądające na sekrety są pomijane i wypisywane, patrz nota przy SEC-4.
7. **MSBuildLocator** na Linuxie, Windows i macOS (AR-3). **Otwarte częściowo:** działa na Linuksie, na Windows i macOS nie uruchamiano.

Otwarte poza tą listą (2026-12-21): testy na Windows i macOS (jedyny workflow w `.github/workflows` to `release.yml` na `ubuntu-latest`, wynik testów z sekcji 10 pochodzi z Linuksa); decyzja o kompaktowaniu harnessa (nadal wyłączone, obok działa własne `/compact`); narzędzie git worktree z FR-T3; publikacja `dotnet tool` (NFR-4); agenci w tle (sekcja 10).

## 10. Status implementacji (2026-12-16, liczby z 2026-12-21)

Zaimplementowane przez agentów, build całej solution i 1549 testów przechodzi (Application 239, Persistence 88, Agent 288, Environment 321, Cli 376, Git 38, Refactoring 75, Roslyn 104, Evals 20). Liczby pochodzą z jednego uruchomienia `dotnet test Ass.slnx` na Linuksie 2026-12-21 (0 niezaliczonych, 0 pominiętych); `LoadBenchmark` jest w tej liczbie, ale bez `ASS_BENCH_SLN` niczego nie mierzy. W `dotnet test` nie ma testów z prawdziwym LLM: służy do nich ręcznie uruchamiany harness `evals/Ass.Evals` (wymaga klucza API). Brak wyniku benchmarku na dużym solution. Stan z 2026-12-16: 414 testów.

Odstępstwa od specyfikacji:
- **Infrastructure rozbite na pięć projektów** (`Roslyn`, `Refactoring`, `Environment`, `Git`, `Persistence`) dla równoległej pracy. Do scalenia, jeśli wolimy jeden projekt.
- **FR-H1 kompaktowanie wyłączone domyślnie** (`AgentFeatureOptions.EnableCompaction=false`): w harnessie 1.29.0 przy włączonym kompaktowaniu i `TodoProvider` model traci historię po przebiegu z jednym wywołaniem modelu i niezmienioną listą todo (obserwacja agenta, przyczyna nieustalona).
- **`run_shell`**: zatwierdzanie per wywołanie realizuje `IApprovalAutoResolver` w `AgentRunner` (polityka Allow/Deny), bo `ApprovalRequiredAIFunction` jest statyczne.
- **`/mode`** działa przez notkę do modelu, bo runner nie ma API zmiany trybu. (stan 2026-12-21: nieaktualne. `AgentRunner.SetModeAsync` ustawia tryb od razu w sesji; notka do modelu została jako ścieżka zapasowa, gdy ustawienie się nie powiedzie.)
- **Zmiana konfiguracji (decyzja użytkownika, 2026-12-16):** `appsettings.json` obok programu + zmienne środowiskowe (CFG-1). Polityki projektowe (`.ass/settings.json`) usunięte, listy allow/deny globalne; `ISettingsProvider.SaveProjectSettingAsync` zastąpiono `RememberGitInitDeclinedAsync`. Stary płaski `settings.json` użytkownika nie jest już czytany.
- **Jeden plik konfiguracji (decyzja użytkownika, 2026-12-16):** usunięto plik nadpisań użytkownika `appsettings.user.json` (i logikę XDG/APPDATA dla konfiguracji). Jedynym plikiem jest `appsettings.json` obok programu; zmienne środowiskowe nadal go nadpisują. Runtime zapisuje do tego samego pliku (CFG-1); przy braku możliwości zapisu zmiana żyje w pamięci procesu z jednym ostrzeżeniem.
- **Jeden dostawca (decyzja użytkownika, 2026-12-16):** usunięto dostawców anthropic, openrouter i ollama (oraz pakiety Anthropic i OllamaSharp). Zostaje jeden dostawca `openai` (endpoint zgodny z OpenAI, Chat Completions) z konfigurowalnym `Ass:Endpoint` (domyślnie `https://api.openai.com/v1`) i `Ass:Headers` (nagłówki HTTP dodawane do każdego żądania; `Authorization` nadpisuje domyślny bearer). `Ass:Provider` jest opcjonalne (domyślnie `openai`), `Ass:ApiKey` opcjonalny (dane uwierzytelniające mogą być w nagłówkach); wymagany jest tylko `Ass:Model`. Skróty klucza: `ASS_API_KEY`, `OPENAI_API_KEY`. Hash zgodności sesji nadal zależy od dostawcy i modelu, nie od endpointu ani nagłówków.
- **Zapis ustawień** (do `appsettings.json` obok programu) przepisuje JSON i gubi komentarze. **Logi** w katalogu danych użytkownika, nie w `.ass/`.
- `Restore`: częściowa porażka to sukces z niepustym `RestoreReport.Errors`.
- **Poprawki po przeglądzie kodu (2026-12-16):** (1) parser shella traktuje `$'...'`, `$"..."` i `#` jako konstrukcje niebezpieczne (zawsze zgoda); (2) wbudowana allow-lista sprawdza też argumenty: ścieżki bezwzględne, `~`, `..`, `$`, flagi git (`--no-index`, `--output`, `--ext-diff`, ...) i dotnet (`-p:`, `-t:`, `-l` poza `console`, `--settings`, ...) wymagają zgody; (3) `.ass/sessions/` i `.ass/memory/` trafiają do `.git/info/exclude` (poza commitami i checkpointami; `.ass/skills` zostaje śledzone); (4) `write_file`/`edit_file` wpychają nowy tekst do załadowanego workspace Roslyn (bez przeładowania); (5) `ProjectMemory` i skille odrzucają dowiązania wychodzące poza katalog solution (także dowiązany `.ass` i pliki); (6) `/undo` działa, gdy solution jest podkatalogiem większego repo (`diff-tree --relative`); (7) `Ass:ShellTimeout` i `Ass:ShellMaxOutputBytes` są czytane, a timeout żądany przez model jest ograniczony do 30 min; (8) change_signature przepisuje deklarację także gdy wywołania są w innych plikach, odrzuca metody rozszerzające oraz referencje, których nie umie przepisać (grupy metod); (9) tymczasowy plik `appsettings.json` powstaje od razu z docelowymi uprawnieniami.
- **Nowy wygląd TUI (2026-12-16, wariant E „minimalistyczny”):** brak ramek i paneli, dim jako kolor drugoplanowy i jeden ciepły akcent; linia `── model · tryb ──` nad polem wpisywania (prompt `›`), narzędzia jako jedna przygaszona linia, diff z tłem dodanych/usuniętych linii, zgoda jednym klawiszem w strumieniu (`y` zatwierdź, `a` zawsze, `d` cały diff, `n` lub Esc odrzuć; Enter nie zatwierdza). Motyw jasny: zmienna `ASS_THEME=light`. Pasek stanu w stylu nvim przypięty do ostatniego wiersza (chip trybu PLAN/EXECUTE, model, katalog solution; region przewijania DECSTBM; wyłączony przy przekierowanym wyjściu lub bez ANSI). Prototypy: `prototypes/TuiMinimal` (Spectre.Console) i `prototypes/TuiNvim` (Terminal.Gui, odrzucony).
- **Funkcje z 2026-12-16 (druga fala):** Shift+Tab i `/mode` ustawiają tryb od razu w sesji (AgentModeProvider); `load_skill` i `read_skill_resource` są zatwierdzane automatycznie, `run_skill_script` nadal pyta; tokeny i koszt na pasku stanu, `Ass:InputPricePerMillionTokens`, `Ass:OutputPricePerMillionTokens`, `Ass:SessionTokenBudget`, `/usage`, `/budget`; `/commit` (zgoda `y`) i `/diff`; `/memory` oraz reguły `.ass/rules/*.md`; narzędzia `build_project` i `run_tests` z parsowaniem błędów i sekcją „Fixing build and test failures” w prompcie; nowe podglądy refaktoryzacji `preview_extract_interface`, `preview_move_type_to_file`, `preview_rename_file_to_type`, `preview_generate_test_skeleton` (zmiany plików: tworzenie i zmiana nazwy). **Agenci w tle: niezaimplementowani**, bo harness przyjmuje tylko gotowe agenty, zgody dzieci nie docierają do `IApprovalHandler` i brak zdarzeń startu/końca.
- **Znane, niezałatwione** (sprawdzone w kodzie 2026-12-21): `run_skill_script` jest wystawiony bez runnera skryptów (w kodzie projektu nie ma runnera; zachowania harnessa nie sprawdzano ponownie) i zawsze wymaga zgody; pliki `.ass/MEMORY.md`, `ASS.md`, `CLAUDE.md` i `.ass/rules/*.md` z repo trafiają do promptu bez pytania o zgodę (jak w innych agentach kodujących); `dotnet build` i `dotnet test` z wbudowanej allow-listy uruchamiają targety MSBuild z repozytorium; podglądy edycji plików projektu nie wygasają po czasie i nie są czyszczone przy nowej rozmowie (patrz nota przy FR-R5); narzędzia git worktree nie ma (FR-T3). Załatwione: `load_skill` i `read_skill_resource` są zatwierdzane automatycznie (`AgentRunner.AutoApprovedSkillTools`), więc wpis „`load_skill` wymaga zgody przy każdym użyciu” jest nieaktualny.
- **Cykl życia workspace Roslyn (2026-12-21):** AR-3a w brzmieniu „workspace na turę” zastąpione strategią z AR-3g: jeden workspace na sesję, sprawdzany z dyskiem na początku tury i po narzędziach mogących zmienić pliki (odcisk: czas modyfikacji i długość, SHA-256 dla świeżo zapisanych plików). Zmienione `.cs` są czytane ponownie w miejscu, nowe i usunięte `.cs` są dodawane lub usuwane przyrostowo w projektach z domyślnymi globami, pełne przeładowanie następuje po zmianie plików wejściowych builda lub gdy właściciel pliku jest niepewny. Nieużywany workspace jest zwalniany po 30 minutach (`RoslynWorkspaceOptions.IdleUnloadAfter`). Benchmark AR-3h (`LoadBenchmark`) mierzy też koszt rewalidacji i pamięć.
- **Runda optymalizacji (2026-12-20):** bez zmiany zakresu funkcji, mniej pracy na wywołanie. Roslyn: workspace trzymany między turami i sprawdzany z dyskiem, odświeżanie w tle po narzędziach unieważniających, mapa repozytorium (`repo_map`) cache'owana per dokument. Git: mniej procesów na checkpoint, pomijanie checkpointu o niezmienionym drzewie i dla poleceń shell wyraźnie tylko do odczytu, retencja 200 checkpointów, limit czasu procesu git (5 minut) i limit wyjścia. Konfiguracja: ponowny odczyt `appsettings.json` tylko po zmianie czasu modyfikacji, rozmiaru lub zmiennych `ASS_` (nota przy CFG-1); host nie obserwuje już konfiguracji w katalogu roboczym. Lekcje: cache sparsowanych plików, liczniki użycia przeniesione do `.ass/state/lesson-usage.json` (poza gitem). Sesje: surowy JSON i małe pliki `<id>.meta.json` do listowania. Agent: przycinanie nieaktualnych i starych wyników narzędzi (`Ass:HistoryPruning`), grupy narzędzi `ef_*`, `knowledge_*`, `openspec_*` wystawiane tylko gdy mogą działać (`ToolFeatures`), krótsze opisy narzędzi, jawny limit bezczynności i ponowienia klienta czatu. Środowisko: szybsze grep, glob, odczyt plików i diff, zapamiętana ostatnia ocena polityki poleceń. TUI: tańsze przerysowania edytora linii i renderera strumienia.
- **Runda A/B (2026-12-21):** podglądy (refaktoryzacje, formatowanie, diffy do promptu zgody) przeżywają granicę tury, o ich ważności decyduje wiek i odcisk plików (nota przy FR-R5), a nowa rozmowa je czyści; tokeny podagenta `explore` wliczane do tury i sesji; pomiar cache promptu: tokeny wejściowe z cache w `/usage` (liczba i udział, ostrzeżenie po 3 wywołaniach modelu bez żadnego), w koszcie przez `Ass:CachedInputPricePerMillionTokens` i w evalach; `/commit` pokazuje jeden diff względem `HEAD` z jednego procesu git; diagnostyka całego solution analizuje jeden target framework na projekt i dodaje notę `ASS-SINGLE-TARGET`; hierarchia wywołań ma osobny budżet i osobny znacznik obcięcia dla wywołujących i wywoływanych; przycinanie historii rozpoznaje odczyty zastąpione przez narzędzia `apply_*`, a TUI pokazuje, że wyniki przycięto; workspace Roslyn dodaje i usuwa pliki `.cs` przyrostowo, rewalidacja jest anulowalna, nieużywany workspace jest zwalniany; edytor linii rysuje wklejony tekst raz; `GitIgnore` przeszukuje reguły od końca; krótsze definicje narzędzi.

Do zrobienia (stan 2026-12-21): benchmark AR-3h na dużym solution (kod benchmarku jest, wyniku brak); testy na Windows i macOS (nie uruchamiano nigdzie); decyzja o kompaktowaniu harnessa (nadal wyłączone, `/compact` działa niezależnie); scalenie lub zostawienie podziału Infrastructure (pięć projektów, bez zmian). Zrobione: katalogu `spike/` nie ma w repozytorium (sekcja 8); do testów z prawdziwym LLM istnieje harness `evals/Ass.Evals`, uruchamiany ręcznie, jego wyników w repozytorium nie ma.
