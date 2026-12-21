# Agent kodujący w C# — specyfikacja wymagań

Status: wersja robocza po analizie (2026-12-16). Punkty oznaczone **[DO WERYFIKACJI]** wymagają sprawdzenia na zainstalowanych pakietach.

## 1. Cel i zakres

Interaktywny asystent programisty w stylu Claude Code, działający w terminalu na lokalnym solution C#/.NET.

- Zakres językowy: wyłącznie C# / .NET (`.sln`, `.slnx`, `.csproj`). Inne języki poza zakresem.
- Dostawca LLM za abstrakcją `IChatClient` (Microsoft.Extensions.AI); dostarczany jest jeden: endpoint zgodny z OpenAI (patrz sekcja 10, 2026-12-16).
- Rdzeń agenta: Microsoft Agent Framework (MAF) i `chatClient.AsHarnessAgent()`.

## 2. Stos technologiczny

| Obszar | Wybór |
|---|---|
| Analiza i modyfikacja kodu | Roslyn (`MSBuildWorkspace`, MSBuildLocator) |
| Agent | MAF, pakiet `Microsoft.Agents.AI.Harness` (wersja **[DO WERYFIKACJI]**) |
| Abstrakcja LLM | `Microsoft.Extensions.AI` (`IChatClient`) |
| CQRS / mediacja | Source generator Mediator (zakładana biblioteka `martinothamar/Mediator`) |
| DI | `Microsoft.Extensions.DependencyInjection` / Generic Host |
| UI | Spectre.Console, tryb liniowy ze strumieniowaniem |
| Telemetria i logi | OpenTelemetry, Serilog (strukturalne logi) |
| Platformy | Linux, Windows, macOS |

## 3. Wymagania funkcjonalne

### 3.1 Harness MAF (`AsHarnessAgent`)

Fakty z dokumentacji ([concepts](https://learn.microsoft.com/en-us/agent-framework/concepts/harness), [get-started](https://learn.microsoft.com/en-us/agent-framework/get-started/harness)):

- `AIAgent agent = chatClient.AsHarnessAgent(new HarnessAgentOptions { ... });` jest skrótem dla `new HarnessAgent(chatClient, options)`.
- Stan (todo, tryb, pamięć plikowa, zatwierdzenia) żyje w `AgentSession`, tworzonej przez `agent.CreateSessionAsync()`. Odpowiedzi: `agent.RunStreamingAsync(input, session)`.
- Opcje: `Name`, `HarnessInstructions`, `ChatOptions` (Instructions, Tools), `MaxContextWindowTokens` + `MaxOutputTokens` (włączają domyślne kompaktowanie), `CompactionStrategy`, `ChatHistoryProvider`, `AIContextProviders`, `AgentModeProviderOptions`, `ToolApprovalAgentOptions` (`AutoApprovalRules`), `FileAccessStore`, `BackgroundAgents`, `LoopEvaluators`.
- Flagi wyłączające: `DisableTodoProvider`, `DisableAgentModeProvider`, `DisableFileMemory`, `DisableAgentSkillsProvider`, `DisableWebSearch`, `DisableToolAutoApproval`, `DisableOpenTelemetry`, `DisableCompaction` i dwie flagi dotyczące bindowania odpowiedzi zatwierdzeń.

Decyzje dla projektu:

- **FR-H1.** Włączone: todo, tryby plan/execute (domyślnie plan), pamięć plikowa, kompaktowanie (obowiązkowo ustawić `MaxContextWindowTokens` i `MaxOutputTokens` zależnie od modelu), OpenTelemetry.
- **FR-H2.** Wyłączone w MVP: web search (`DisableWebSearch`), background agents, loop evaluators. Agent Skills **włączone**, w tym skille z katalogu projektu (decyzja). Skille z repo to wejście niezaufane, więc:
  - **FR-H2a.** Źródło skilli ustawiamy jawnie przez `AgentSkillsSource` (katalog użytkownika plus katalog projektu). Nie polegamy na domyślnym odkrywaniu z bieżącego katalogu roboczego.
  - **FR-H2b.** Skille z projektu wymagają jednorazowej zgody użytkownika dla danego katalogu/zestawu (trust prompt z listą nazw skilli). Decyzja jest zapamiętywana w jedynym pliku konfiguracji `appsettings.json` obok programu (klucz `Ass:TrustedSkillSets`; plik leży poza repozytorium, więc sklonowany projekt nie może sam siebie zaufać; zaufanie nigdy nie jest czytane z `.ass/` projektu), a zmiana zawartości skilla (hash) unieważnia zaufanie.
  - **FR-H2c.** Ładowanie plików skilli podlega SEC-1 (tylko w katalogu solution), a narzędzia i polecenia, które skill uruchamia, podlegają zatwierdzaniu z FR-A1 oraz listom z SEC-2. Skill nie może rozszerzyć własnych uprawnień.
- **FR-H3.** Własne narzędzia plikowe i shellowe są rejestrowane przez `ChatOptions.Tools`. Czy harness ma wbudowany shell i dostęp do plików dla C#, jest **[DO WERYFIKACJI]**. Dokumentacja opisuje shell tylko jako osobny pakiet, a `FileAccessStore` jako opt-in.

### 3.2 Narzędzia Roslyn

- **FR-R1 Nawigacja semantyczna:** find references, go to definition, symbole typów i członków, hierarchia dziedziczenia, outline pliku.
- **FR-R2 Diagnostyka:** błędy i ostrzeżenia kompilatora oraz analizatorów bez pełnego `dotnet build`.
- **FR-R3 Refaktoryzacje:** rename symbolu, extract method, zmiana sygnatury, organize usings, code fixes z analizatorów. Każda refaktoryzacja działa w dwóch krokach (patrz FR-R5).
- **FR-R5 Podział preview/apply (decyzja).** `ApprovalRequiredAIFunction` pyta o zgodę przed wykonaniem narzędzia, a diff refaktoryzacji istnieje dopiero po obliczeniu zmian. Dlatego:
  - narzędzie **preview** (bez zgody, tylko odczyt) oblicza zmiany Roslyn, zapisuje je pod identyfikatorem w pamięci procesu (ograniczona liczba wpisów, wygasają po 30 minutach; podgląd przeżywa granicę tury, żeby użytkownik mógł go zatwierdzić w następnej) i zwraca diff oraz identyfikator,
  - narzędzie **apply** (z zatwierdzaniem) przyjmuje identyfikator, a TUI pokazuje zapisany diff w prompcie. Zapis na dysk następuje dopiero po zgodzie.
  - Apply odrzuca identyfikator, jeśli stan plików zmienił się po podglądzie (walidacja odcisku plików objętych zmianą).
  - Ten sam wzorzec posłuży później do zbiorczego changesetu (FR-A5).
- **FR-R4 Edycja syntaktyczna:** modyfikacje przez drzewo składni (`SyntaxRewriter`) z zachowaniem formatowania.

### 3.3 Pozostałe narzędzia (MVP)

- **FR-T1 Pliki i wyszukiwanie:** read, write, edit, glob, grep, z poszanowaniem `.gitignore`.
- **FR-T2 Shell, build, test:** `dotnet build/test/run` i inne polecenia, z zatwierdzaniem, timeoutem i limitem outputu.
- **FR-T3 Git:** status, diff, commit, branch, worktree.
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
- **FR-U4.** Slash commands: `/todos`, `/mode`, `/exit` (jak w przykładowej konsoli MAF), plus własne: `/clear`, `/resume`, `/model`, `/compact`, `/undo`. Historia wejścia.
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
  - **AR-3a. Workspace na turę agenta** (scoped lifetime w DI). Wywołania w jednej turze współdzielą załadowany stan, a po turze workspace jest zwalniany. Odświeżony stan jest gwarantowany per tura.
  - **AR-3b. Ładowanie zawężone.** Narzędzia lokalne (outline, diagnostyka pliku) używają `OpenProjectAsync` dla projektu zawierającego plik, bez ładowania całego solution. Narzędzia wymagające całego grafu (rename, find references) ładują więcej.
  - **AR-3c. Grubsze narzędzia** (patrz FR-R5): mniej wywołań, więc mniej ładowań i tokenów.
  - **AR-3d. Prefetch.** Ładowanie workspace startuje w tle (przy starcie aplikacji i po unieważnieniu), równolegle z odpowiedzią modelu.
  - **AR-3e. Serializacja dostępu.** Harness może wywołać narzędzia równolegle, a `Workspace` i `Solution` nie mogą być modyfikowane współbieżnie. Dostęp jest serializowany w `IWorkspaceService` (np. semafor).
  - **AR-3f. Unieważnianie.** Zapisy z naszych narzędzi są nanoszone w pamięci (`Solution.WithDocumentText`) bez przeładowania. Zmiany `.csproj`, `.sln`, `Directory.Build.*` i `.editorconfig` powodują pełne przeładowanie. Uruchomienie shella lub gita unieważnia workspace, z wyjątkiem poleceń, które nie zmieniają plików źródłowych (lista do ustalenia przy implementacji). Build zmienia `obj/` i pliki generowane, więc przy `dotnet build` ponowne ładowanie nie jest wymagane, o ile nie zmieniono plików wejściowych (do weryfikacji).
  - **AR-3g. Droga rozwoju (poza MVP, planowana jako pierwsza optymalizacja po pomiarze).** Cache `Solution` między turami z walidacją odcisku plików (czas modyfikacji lub hash `.cs`, `.csproj`, `.sln`, `Directory.Build.*`, `.editorconfig`), bez `FileSystemWatcher`, aby zachować zgodność między platformami. `IWorkspaceService` projektujemy tak, by dodać tę strategię bez zmian w handlerach.
  - **AR-3h. Pomiar.** Benchmark `OpenSolutionAsync` i `OpenProjectAsync` na największym solution użytkownika (lub publicznym repo open source) wchodzi do pierwszych zadań implementacji. Wynik weryfikuje, czy AR-3a do AR-3f wystarczają.
  - Obsługa MSBuildLocator na różnych platformach do zaprojektowania.
- **AR-4.** Zależności wskazują do środka. Application nie zna MAF ani Spectre.Console. Granica MAF leży w Infrastructure, a adaptery narzędzi w warstwie kompozycji.

## 5. Bezpieczeństwo

- **SEC-1.** Odczyt i zapis ograniczone do katalogu solution. Obsługa ścieżek względnych (`..`) i symlinków, kanonizacja ścieżek przed sprawdzeniem.
- **SEC-2.** Allow/deny lista poleceń shell, konfigurowalna.
- **SEC-3.** Timeout, limit rozmiaru outputu i anulowanie (Ctrl+C) dla procesów.
- **SEC-4 (decyzja).** Git jako warunek działania. Przed turą agent tworzy checkpoint w gicie (commit na ukrytym refie lub stash), a `/undo` cofa do niego. Gdy katalog solution nie jest repozytorium git, agent **przy starcie pyta użytkownika, czy utworzyć repo** (`git init`). Po zgodzie inicjalizuje repo (zgoda jak dla każdej operacji zapisującej, FR-A1) i tworzy początkowy commit bazowy, aby `/undo` miało punkt odniesienia. Po odmowie agent działa bez checkpointów i `/undo` (komenda zwraca jasny komunikat), a w TUI widoczne jest ostrzeżenie. Odmowę zapamiętujemy per katalog w pliku nadpisań użytkownika (`Ass:GitInitDeclinedRoots`, kanoniczne ścieżki; `OfferGitInit` jest wyliczane), żeby nie pytać przy każdym starcie (CFG-1). Szczegóły początkowego commitu (np. co z plikami spoza `.gitignore`, w tym potencjalnymi sekretami) do ustalenia przy implementacji. Własne snapshoty plików poza zakresem.
- **SEC-5.** Klucze API oraz **wartości nagłówków `Ass:Headers`** (traktowane jak sekrety, rejestrowane w redakcji logów, nigdy w komunikatach błędów) nigdy w repozytorium (projekt nie jest już źródłem konfiguracji). Dozwolone w `appsettings.json` obok programu (poza repo) oraz ze zmiennych środowiskowych (w development zalecane `ASS_API_KEY`). Nie trafiają do logów ani telemetrii; program nigdy nie zapisuje `ApiKey` ani `Headers` (zapisy w czasie działania dotyczą tylko innych kluczy, tego samego pliku). `TrustedSkillSets` z `appsettings.json` lub środowiska, nigdy z projektu.

## 5a. Konfiguracja

- **CFG-1 (decyzja, zmieniona 2026-12-16).** Jest dokładnie **jeden plik konfiguracji**: standardowy `appsettings.json` **obok programu** (`AppContext.BaseDirectory`), czytany przez `Microsoft.Extensions.Configuration` (sekcja `Ass` bindowana do `AssSettings`). Plik użytkownika (`appsettings.user.json`) nie istnieje. Źródła od najniższego priorytetu: (1) `appsettings.json` (brak pliku = domyślne + wskazówki pierwszego uruchomienia), (2) zmienne środowiskowe z prefiksem `ASS_` i `__` jako separatorem sekcji (np. `ASS_Ass__Model`) oraz skróty klucza `OPENAI_API_KEY`, `ASS_API_KEY` (to nie plik). Nagłówki HTTP: `Ass:Headers` (np. `ASS_Ass__Headers__X-Tenant`). Zapisy w czasie działania (`/model`, odmowa `git init` jako `Ass:GitInitDeclinedRoots`, zaufane zestawy skilli `Ass:TrustedSkillSets`) idą do tego samego `appsettings.json`: zapis atomowy (plik tymczasowy + przeniesienie w tym samym katalogu), pozostałe klucze zachowane, jedno blokowane przejście zapisu, tryb Unix istniejącego pliku zachowany (restrykcyjny 0600 pozostaje, współdzielony nie jest zaostrzany). Program nigdy nie zapisuje `ApiKey` ani `Headers`. Gdy plik/katalog jest tylko do odczytu (np. dotnet tool), zmiana zostaje w pamięci bieżącego procesu, a użytkownik dostaje jedno jednoliniowe ostrzeżenie (ścieżka + powód, bez sekretów). Ustawienia są czytane ponownie przy każdym `LoadAsync`, więc zmiana jest od razu widoczna w bieżącym procesie. Przy `dotnet run` czytany jest plik z katalogu wyjściowego builda (kopiowany z `src/Ass.Cli/appsettings.json` przy przebudowie tylko jeśli źródło jest nowsze); w czasie developmentu zalecane `ASS_API_KEY`, by klucz nie trafił do śledzonego pliku. **Polityki projektowe zniesione:** plik `.ass/settings.json` nie jest już źródłem konfiguracji, a listy allow/deny poleceń są globalne.
- **CFG-2 (decyzja, zmieniona 2026-12-16).** Katalog `.ass/` w projekcie zostaje wyłącznie na sesje, pamięć i skille projektu, bez ustawień. Nazwa produktu jest roboczą nazwą projektu i zmiana wymaga tylko zmiany stałej. Klucze API nie mogą trafić do repozytorium, a `appsettings.json` obok programu nie jest w żadnym repo. Dane z `.ass/` nigdy nie są źródłem konfiguracji ani zaufania.
- **CFG-3 (decyzja).** `/model` zostaje w MVP (zapisuje wybór do `appsettings.json`, patrz CFG-1). Zmiana modelu w trakcie sesji musi przejść kontrolę zgodności z FR-S2: jeśli nowy model/dostawca czyni zapisany stan sesji niezgodnym, agent ostrzega i proponuje nową sesję zamiast cichego kontynuowania. Flagi CLI nie weszły do MVP.

## 6. Wymagania niefunkcjonalne

- **NFR-1.** Cross-platform: Linux, Windows, macOS (ścieżki, shell, MSBuild locator).
- **NFR-2.** Telemetria OpenTelemetry (wywołania modelu i narzędzi, tokeny) i strukturalne logi. Harness ma OpenTelemetry włączone domyślnie (`DisableOpenTelemetry`). Koszt jest otwartym punktem.
- **NFR-3.** Testy jednostkowe handlerów z fałszywym `IChatClient` i testy integracyjne Roslyn na przykładowych solution.
- **NFR-4.** Dystrybucja jako `dotnet tool`: poza MVP.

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

Do zrobienia na początku implementacji:

1. **Pomiar ładowania Roslyn** (AR-3h): `OpenSolutionAsync` i `OpenProjectAsync` na największym solution użytkownika. Wynik weryfikuje AR-3a do AR-3f.
2. **Weryfikacja pakietu shell** `Microsoft.Agents.AI.Tools.Shell` (wersja preview): zawartość API, sposób zatwierdzania, ograniczenia. Decyzja, czy używamy go, czy własnego narzędzia shell (FR-T2, SEC-2, SEC-3).
3. **`AgentFileStore`**: czy da się podpiąć własną implementację ograniczoną do katalogu solution (SEC-1), czy FR-T1 realizujemy wyłącznie własnymi narzędziami.
4. **Serializacja sesji** (FR-S1, FR-S2): rzeczywisty przebieg `SerializeSessionAsync`/`DeserializeSessionAsync` i wykrywanie niezgodności konfiguracji.
5. **Unieważnianie workspace po shellu i buildzie** (AR-3f): czy `dotnet build` wymaga przeładowania oraz które polecenia uznajemy za niezmieniające źródeł.
6. **Początkowy commit przy `git init`** (SEC-4): obsługa potencjalnych sekretów w katalogu (ostrzeżenie lub lista plików do zatwierdzenia).
7. **MSBuildLocator** na Linuxie, Windows i macOS (AR-3).

## 10. Status implementacji (2026-12-16)

Zaimplementowane przez agentów, build całej solution i 414 testów przechodzi (Application 30, Persistence 27, Agent 59, Environment 128, Cli 90, Git 18, Refactoring 27, Roslyn 39). Brak testów z prawdziwym LLM i brak benchmarku na dużym solution.

Odstępstwa od specyfikacji:
- **Infrastructure rozbite na pięć projektów** (`Roslyn`, `Refactoring`, `Environment`, `Git`, `Persistence`) dla równoległej pracy. Do scalenia, jeśli wolimy jeden projekt.
- **FR-H1 kompaktowanie wyłączone domyślnie** (`AgentFeatureOptions.EnableCompaction=false`): w harnessie 1.29.0 przy włączonym kompaktowaniu i `TodoProvider` model traci historię po przebiegu z jednym wywołaniem modelu i niezmienioną listą todo (obserwacja agenta, przyczyna nieustalona).
- **`run_shell`**: zatwierdzanie per wywołanie realizuje `IApprovalAutoResolver` w `AgentRunner` (polityka Allow/Deny), bo `ApprovalRequiredAIFunction` jest statyczne.
- **`/mode`** działa przez notkę do modelu, bo runner nie ma API zmiany trybu.
- **Zmiana konfiguracji (decyzja użytkownika, 2026-12-16):** `appsettings.json` obok programu + zmienne środowiskowe (CFG-1). Polityki projektowe (`.ass/settings.json`) usunięte, listy allow/deny globalne; `ISettingsProvider.SaveProjectSettingAsync` zastąpiono `RememberGitInitDeclinedAsync`. Stary płaski `settings.json` użytkownika nie jest już czytany.
- **Jeden plik konfiguracji (decyzja użytkownika, 2026-12-16):** usunięto plik nadpisań użytkownika `appsettings.user.json` (i logikę XDG/APPDATA dla konfiguracji). Jedynym plikiem jest `appsettings.json` obok programu; zmienne środowiskowe nadal go nadpisują. Runtime zapisuje do tego samego pliku (CFG-1); przy braku możliwości zapisu zmiana żyje w pamięci procesu z jednym ostrzeżeniem.
- **Jeden dostawca (decyzja użytkownika, 2026-12-16):** usunięto dostawców anthropic, openrouter i ollama (oraz pakiety Anthropic i OllamaSharp). Zostaje jeden dostawca `openai` (endpoint zgodny z OpenAI, Chat Completions) z konfigurowalnym `Ass:Endpoint` (domyślnie `https://api.openai.com/v1`) i `Ass:Headers` (nagłówki HTTP dodawane do każdego żądania; `Authorization` nadpisuje domyślny bearer). `Ass:Provider` jest opcjonalne (domyślnie `openai`), `Ass:ApiKey` opcjonalny (dane uwierzytelniające mogą być w nagłówkach); wymagany jest tylko `Ass:Model`. Skróty klucza: `ASS_API_KEY`, `OPENAI_API_KEY`. Hash zgodności sesji nadal zależy od dostawcy i modelu, nie od endpointu ani nagłówków.
- **Zapis ustawień** (do `appsettings.json` obok programu) przepisuje JSON i gubi komentarze. **Logi** w katalogu danych użytkownika, nie w `.ass/`.
- `Restore`: częściowa porażka to sukces z niepustym `RestoreReport.Errors`.
- **Poprawki po przeglądzie kodu (2026-12-16):** (1) parser shella traktuje `$'...'`, `$"..."` i `#` jako konstrukcje niebezpieczne (zawsze zgoda); (2) wbudowana allow-lista sprawdza też argumenty: ścieżki bezwzględne, `~`, `..`, `$`, flagi git (`--no-index`, `--output`, `--ext-diff`, ...) i dotnet (`-p:`, `-t:`, `-l` poza `console`, `--settings`, ...) wymagają zgody; (3) `.ass/sessions/` i `.ass/memory/` trafiają do `.git/info/exclude` (poza commitami i checkpointami; `.ass/skills` zostaje śledzone); (4) `write_file`/`edit_file` wpychają nowy tekst do załadowanego workspace Roslyn (bez przeładowania); (5) `ProjectMemory` i skille odrzucają dowiązania wychodzące poza katalog solution (także dowiązany `.ass` i pliki); (6) `/undo` działa, gdy solution jest podkatalogiem większego repo (`diff-tree --relative`); (7) `Ass:ShellTimeout` i `Ass:ShellMaxOutputBytes` są czytane, a timeout żądany przez model jest ograniczony do 30 min; (8) change_signature przepisuje deklarację także gdy wywołania są w innych plikach, odrzuca metody rozszerzające oraz referencje, których nie umie przepisać (grupy metod); (9) tymczasowy plik `appsettings.json` powstaje od razu z docelowymi uprawnieniami.
- **Nowy wygląd TUI (2026-12-16, wariant E „minimalistyczny”):** brak ramek i paneli, dim jako kolor drugoplanowy i jeden ciepły akcent; linia `── model · tryb ──` nad polem wpisywania (prompt `›`), narzędzia jako jedna przygaszona linia, diff z tłem dodanych/usuniętych linii, zgoda jednym klawiszem w strumieniu (`y` zatwierdź, `a` zawsze, `d` cały diff, `n` lub Esc odrzuć; Enter nie zatwierdza). Motyw jasny: zmienna `ASS_THEME=light`. Pasek stanu w stylu nvim przypięty do ostatniego wiersza (chip trybu PLAN/EXECUTE, model, katalog solution; region przewijania DECSTBM; wyłączony przy przekierowanym wyjściu lub bez ANSI). Prototypy: `prototypes/TuiMinimal` (Spectre.Console) i `prototypes/TuiNvim` (Terminal.Gui, odrzucony).
- **Funkcje z 2026-12-16 (druga fala):** Shift+Tab i `/mode` ustawiają tryb od razu w sesji (AgentModeProvider); `load_skill` i `read_skill_resource` są zatwierdzane automatycznie, `run_skill_script` nadal pyta; tokeny i koszt na pasku stanu, `Ass:InputPricePerMillionTokens`, `Ass:OutputPricePerMillionTokens`, `Ass:SessionTokenBudget`, `/usage`, `/budget`; `/commit` (zgoda `y`) i `/diff`; `/memory` oraz reguły `.ass/rules/*.md`; narzędzia `build_project` i `run_tests` z parsowaniem błędów i sekcją „Fixing build and test failures” w prompcie; nowe podglądy refaktoryzacji `preview_extract_interface`, `preview_move_type_to_file`, `preview_rename_file_to_type`, `preview_generate_test_skeleton` (zmiany plików: tworzenie i zmiana nazwy). **Agenci w tle: niezaimplementowani**, bo harness przyjmuje tylko gotowe agenty, zgody dzieci nie docierają do `IApprovalHandler` i brak zdarzeń startu/końca.
- **Znane, niezałatwione:** `load_skill` wymaga zgody przy każdym użyciu (harness); `run_skill_script` jest wystawiony bez runnera skryptów; plik `CLAUDE.md`/`ASS.md` z repo trafia do promptu bez pytania o zgodę (jak w innych agentach kodujących); `dotnet build` z allow-listy uruchamia targety MSBuild z repozytorium.
- **Cykl życia workspace Roslyn (2026-12-21):** AR-3a w brzmieniu „workspace na turę” zastąpione strategią z AR-3g: jeden workspace na sesję, sprawdzany z dyskiem na początku tury i po narzędziach mogących zmienić pliki (odcisk: czas modyfikacji i długość, SHA-256 dla świeżo zapisanych plików). Zmienione `.cs` są czytane ponownie w miejscu, nowe i usunięte `.cs` są dodawane lub usuwane przyrostowo w projektach z domyślnymi globami, pełne przeładowanie następuje po zmianie plików wejściowych builda lub gdy właściciel pliku jest niepewny. Nieużywany workspace jest zwalniany po 30 minutach (`RoslynWorkspaceOptions.IdleUnloadAfter`). Benchmark AR-3h (`LoadBenchmark`) mierzy też koszt rewalidacji i pamięć.

Do zrobienia: benchmark AR-3h na dużym solution, test z prawdziwym LLM, testy na Windows i macOS, decyzja o kompaktowaniu, scalenie lub zostawienie podziału Infrastructure, usunięcie katalogu `spike/`.
