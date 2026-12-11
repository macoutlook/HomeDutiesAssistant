# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A local, offline RAG (retrieval-augmented generation) assistant for household duties (bills, due dates, sewer emptying, etc.). Facts live in YAML files, are embedded and stored in PostgreSQL + pgvector, and answered by a local Ollama LLM. .NET 10. The bundled knowledge base is in Polish, which drives several retrieval choices (see Hybrid retrieval).

The web front-end is **multi-tenant**: every user belongs to exactly one **Home**, and all data (duties, tasks, chat retrieval) is scoped to that Home. Users **self-register** (creating their Home) and there is a per-home admin role plus a global super-admin. The console front-end is single-tenant and operates against a default Home.

## Important gotchas

- **The `Task` model clashes with `System.Threading.Tasks.Task`.** `Models/Task.cs` is in the globally-imported `HomeDutiesAssistant.Models`, so bare `async Task` is ambiguous wherever Models is in scope. The convention: alias `Task` to the framework type — `@using Task = System.Threading.Tasks.Task` in `Components/_Imports.razor` (covers all components) and `using Task = System.Threading.Tasks.Task;` in Core/web `.cs` files that import Models and use bare `Task` (e.g. `HomeService`, `HomeRepository`, web `Program.cs`). The `Task` **model** itself is referenced via a `TaskModel` alias (`TaskRepository`, `TaskService`, `Tasks.razor`). `Task<T>` is never ambiguous (the model is non-generic).
- **The `Home` model clashes with the `Home.razor` page class** (`HomeDutiesAssistant.Web.Components.Pages.Home`). Inside `Pages/*.razor`, `Home` resolves to the page class — reference the model via a `HomeModel` alias (`Users.razor`) or avoid naming it (capture `long homeId`, as `Register.razor` does).
- **All schema is in `db/init`; the app does no DDL.** Adding/changing a table or column means editing the `db/init` SQL **and** recreating the volume (`docker compose down -v && docker compose up -d --build` — wipes all data) — there are no migrations and no `InitializeAsync`. Verify SQL edits on a throwaway container first: a syntax error aborts the whole init under `ON_ERROR_STOP`, leaving a partial DB (this actually happened once with a stray comma in the seed). Details: Database schema below.
- **Adding a field to `Duty`** touches: `ToContext()` (else it's neither embedded nor seen by the model); the `home.duties` table in `db/init/03-home-schema.sql`; `DutySql.Insert`/`Update`/`List`; `DutyRepository.AddDutyParameters` + `ListDutiesAsync`; an input in `Duties.razor`. Note `Duty.DueDate` is `DateOnly?` (`DATE` column): YAML uses YamlDotNet's `DateOnlyConverter` (`yyyy-MM-dd`) in `DataLoader`, and `BillExtractor` reads the LLM's `dueDate` with `DueDateJsonConverter` (invalid → null).
- **`nomic-embed-text` requires task prefixes.** Documents use `search_document: `, queries `search_query: ` (`OllamaOptions.EmbedDocumentPrefix`/`EmbedQueryPrefix`). Change the model → update these and `EmbeddingDimensions` (768) to match the `vector(N)` column (hardcoded in `03-home-schema.sql`; changing it means recreating the table).
- **`data/*.yaml` lives in `HomeDutiesAssistant.Core`** (`<Content>`) and flows to both front-ends' output via the project reference. After editing, re-seed with the console: `dotnet run -- ingest` (the web never ingests). Records upsert by `(home_id, title)`; ingestion seeds into the default Home only.
- **Two `appsettings.json`** (console + web) — keep `Ollama`/`Database`/`Rag` in sync; the web one adds `Serilog` + `Auth`. Both read `data/` from `AppContext.BaseDirectory`.
- **Scope every core call to the current home.** Pages pass the home id from `JwtTokenService.HomeId(principal)` to every service; SQL filters on `home_id`. Mechanics: Multi-tenancy below.
- **Every new UI string must be added to `Localization/SharedResource.pl.resx`** — keys are the English text and a missing key silently falls back to English (see Localization below).
- **Any page or component with event handlers must declare `@rendermode InteractiveServer`.** The layout is static and interactivity is opt-in per page — without it, clicks silently do nothing.
- **Before finishing a change, `dotnet build HomeDutiesAssistant.sln` must succeed with no new warnings** — with no tests and no linter, the build is the only quality gate.
- **Membership is a plain insert** (`HomeSql.InsertUserHome`) — `AssignAsync` only works for a user with no home yet. Moving an existing user between homes would need an explicit `UPDATE` (deliberately not implemented; the Users page assigns on create only).

## Solution layout (3 projects)

The RAG core is transport-agnostic by design, so it lives in a class library that both front-ends reference:

- **`HomeDutiesAssistant.Core`** — models, options, repositories (`Infrastructure/`), services. Owns the canonical `data/*.yaml` facts (`<Content>`). The assembly is `.Core` but namespaces remain `HomeDutiesAssistant.*`.
- **`HomeDutiesAssistant`** — the console front-end (Spectre.Console). Single-tenant (default Home).
- **`HomeDutiesAssistant.Web`** — Blazor Server front-end: auth/roles/self-registration, Identity, Serilog→Seq, Web Push, Caddy-fronted Docker.

Both front-ends repeat the RAG-core DI registrations (options, named `HttpClient`, `OllamaClient`/`DutyRepository`/`HomeRepository`/`HomeService`/`DutyService`/`DataLoader`/`IngestionService`/`RagChatService`) in their own `Program.cs` — **no shared composition root**, so a new/renamed core service must be registered in both. `TaskService`/`TaskRepository` are web-only. The web additionally wires a large auth/identity/logging block the console lacks.

## Database schema — ALL in `db/init` SQL (important)

**The app performs no DDL at runtime.** All schema is raw SQL under @db/init/ (`01-identity-schema`, `02-identity-seed`, `03-home-schema`, `04-home-seed`), run by Postgres via `docker-entrypoint-initdb.d` **only on first init of an empty `pgdata` volume**, in alphabetical order. The `vector` + `pg_trgm` extensions are installed into **`public`** so their types/operators resolve via the default `search_path`.

Two Postgres schemas: **`identity`** (auth) and **`home`** (domain). `public` holds only the extensions. The SQL constant files qualify every table (`home.duties`, `home.tasks`, `home.homes`, `home.user_homes`); Identity access qualifies via EF's `HasDefaultSchema("identity")` in `ApplicationDbContext`.

Schema-change and init-failure rules: see Important gotchas. Additionally, **a hand-created DB not initialized through compose will be missing all schema** and every operation fails — run the four `db/init/*.sql` files manually there.

## Prerequisites & running

Setup, commands and ports: see @README.md ("Quick start", "Running"). Non-obvious points:

- For local `dotnet run`, bring up only the DB: `docker compose up -d pgvector`. Copy `.env.example` to `.env` first — Compose interpolates the whole file, so even `up -d pgvector` fails unless `JWT_SIGNING_KEY` and `SEQ_ADMIN_PASSWORD` are set. The console's `appsettings.json` hardcodes the DB password `home`.
- Ollama must be up at `http://localhost:11434` with `llama3.1:8b` and `nomic-embed-text` pulled.

No tests, no linter. Every web page except `/login`, `/register`, `/denied` is `[Authorize]`d. Seeded super-admin: **`admin` / `ChangeMe!2026`**; new users self-register at `/register`.

## Architecture

The RAG core is transport-agnostic — `RagChatService`/`IngestionService` know nothing about CLI, HTTP, or Blazor.

RAG pipeline (all home-scoped):
- **Ingest** (`IngestionService` ← `DataLoader`): reads `*.yaml` under `data/` into `Duty` records, stamps each with a `HomeId`, `Duty.ToContext()` produces the single canonical sentence that is BOTH embedded and shown to the LLM, `OllamaClient.EmbedDocumentAsync` → 768-dim vector → `DutyRepository.SaveAsync`.
- **Retrieve + answer** (`RagChatService.AskAsync(question, history, homeId, ct)`): embed the question → `DutyRepository.SearchAsync(..., homeId)` returns top-K facts **from that home only** → system prompt pinned to ONLY those facts → `OllamaClient.ChatStreamAsync` streams tokens. `AskAsync` returns a `RagAnswer` whose `Tokens` is a lazy `IAsyncEnumerable` — generation starts when the caller enumerates it.

Core component rules (the rest is readable from file names):
- `OllamaClient` is the only external LLM I/O; its named `HttpClient` (base address, 5-min timeout) is configured in each `Program.cs`.
- All SQL literals live in `Infrastructure/*Sql.cs` (`DutySql`, `HomeSql`, `TaskSql`, `PushSql`) — edit queries there. Repositories do no DDL.
- `DutyService.SaveAsync` re-embeds and enforces `HomeLimits.MaxDuties` (1000); `TaskService` enforces `HomeLimits.MaxTasks` (1000).
- `BillExtractor` (Phi-4-mini ONNX) is web-only and registered **only when the `Onnx` section exists**; `Duties.razor` resolves it as `IEnumerable<BillExtractor>` and falls back to raw text in Notes. The model is bind-mounted (`Onnx__ModelPath`), not baked into the image. Any new bill source must reuse `PdfTextExtractor` + `BillExtractor`.
- `EmailSender` is outbound SMTP only (registration confirmation); it does not receive mail.

### Multi-tenancy: the Home model

- Every `Home` (`home.homes`) owns its duties, tasks, and members. `home.duties` and `home.tasks` carry a `home_id` FK (cascade). Duty uniqueness is **per home**: `UNIQUE (home_id, title)`.
- **`home.user_homes`** maps users→homes: `PRIMARY KEY (user_id)` → **one home per user** (no switching); `home_id` is non-unique → **many users per home**. It lives in the `home` schema (FK `home → identity.users`), keeping `identity` free of any `home` dependency.
- The signed-in user's home id rides in the JWT **`home` claim** (see Auth); `JwtTokenService.HomeId(principal)` returns it as a `long?`, read from a cascading `Task<AuthenticationState>`. The console uses `HomeService.GetDefaultAsync()` (the default `Home`).
- `DutyRepository.SaveAsync` branches on `Duty.Id`: `Id == 0` → `INSERT … ON CONFLICT (home_id, title) DO UPDATE` (re-ingest/create dedupes within the home); `Id > 0` → `UPDATE … WHERE id = $1 AND home_id = $2`. Deletion is by `(id, home_id)`. Ingestion has no orphan cleanup — only the `/duties` UI deletes.

### Console front-end

.NET Generic Host. `Program.cs` wires DI; `App` (a `BackgroundService`) resolves the default Home via `HomeService.GetDefaultAsync` (this first DB call **is** the connectivity check — no DDL), ingests into it if empty, then dispatches to `ConsoleChat` (Spectre.Console) or a one-shot ingest, threading the home id through.

### Web front-end (`HomeDutiesAssistant.Web`)

Blazor Server. Every page is home-scoped (see Important gotchas):

- `Home.razor` (`/`, `[Authorize(CanRead)]`) — chat: `await foreach`s `RagAnswer.Tokens` into a mutable turn, renders `Sources`.
- `Tasks.razor` (`/tasks`, `[Authorize(CanManage)]`) — task list with optional due date + status, and **HTML5 drag-and-drop reordering** (no JS library). Reorder persists the full new order (see Tasks below).
- `Duties.razor` (`/duties`, `[Authorize(CanManage)]`) — create/edit/delete duties over `DutyService`; saving re-embeds immediately.
- `Users.razor` (`/manage/users`, `[Authorize(CanAdminHome)]`) — member management, **scoped**: a `HomeAdmin` sees/manages only their home's members (create member, change role up to `HomeAdmin`, delete) and cannot touch a global `Admin`; an `Admin` sees all users with each one's home and can pick any home/role. Members created here are **confirmed/active immediately**; pending founders show **· pending** with an **Approve** action (the admin-approval mechanism, or a manual override). Last-admin guards prevent demoting/deleting the final `Admin`.
- `Homes.razor` (`/manage/homes`, `[Authorize(CanAdmin)]`) — **super-admin only**: list all homes with their members, create a home, delete a whole home (deletes every member account, then the home — the FK cascade drops that home's duties/tasks/memberships), or delete a single user. Guards block deleting your own home or your own account (so the last global `Admin` can't be removed). Its private `Home`/`User` records win name resolution over the `Home` model and `Home.razor` page class.
- `Register.razor` (`/register`, `[AllowAnonymous]`) — public self-registration: creates the founding user (**unconfirmed**), assigns `HomeAdmin`, creates a **new** home, writes the membership. **No auto-login.** In email mode it collects an email (rejects duplicates) and sends a `/confirm` link; in approval mode it shows "awaiting an administrator's approval." Rolls the account back if the home name is taken.
- `Confirm.razor` (`/confirm`, `[AllowAnonymous]`) — validates the emailed token (`ConfirmEmailAsync`) to confirm a founder's account.
- `Login.razor` / `Denied.razor` use `EmptyLayout`. Login is blocked while `email_confirmed == false`.

Duties in the web are created on `/duties` (no YAML ingestion — see Important gotchas). `DataLoader`/`IngestionService` are still registered in web DI (Scoped) but nothing calls them. Quartz hosts only `Jobs/ReminderJob.cs` (see Web Push), and only when push is configured. `Program.cs` also configures **Serilog** (compact JSON + Seq), **forwarded headers** (trust Caddy's `X-Forwarded-*`), and **Data Protection** key persistence.

### Localization (web-only)

The web UI is English (default) or Polish; LLM answers, Core exceptions, logs and the console are not localized.
- `Localization/SharedResource` (static) holds `SupportedCultures` — **the first entry is the default**. `Program.cs` builds one `IStringLocalizer` via `IStringLocalizerFactory.Create(typeof(SharedResource).FullName!, …)` (a static class can't be `IStringLocalizer<T>`'s `T`); `_Imports.razor` injects it as **`Localizer`**.
- **Keys are the English text** (`@Localizer["Sign in"]`, format keys like `Localizer["Edit duty #{0}", id]`). Translations live in `Localization/SharedResource.pl.resx`; there is no English `.resx` (missing-key rule: see Important gotchas). Role names (`Read`/`Manage`/`HomeAdmin`/`Admin`) are keys too (displayed via `Localizer[role]`; stored values unchanged).
- `LocalizedIdentityErrorDescriber` routes Identity's error messages through the same localizer.
- Culture comes **only** from the `.AspNetCore.Culture` cookie (`UseRequestLocalization`, cookie provider only — `Accept-Language` is ignored). `LanguageSwitcher.razor` (in `MainLayout` and `EmptyLayout`) POSTs to **`/culture`** (antiforgery-protected, local `returnUrl` only), which sets the cookie and redirects. A full reload is required: a Blazor circuit keeps the culture of the request that started it.
- New language: add its culture to `SupportedCultures` and a `SharedResource.<lang>.resx`.

### Tasks (web-only)

- `Models/Task.cs` — `Task` (+ `TaskStatus` enum: `Todo`/`InProgress`/`Done`) in `HomeDutiesAssistant.Models`. Fields include `HomeId`, optional `DueDate` (`DateOnly?`), and `Priority` (manual drag order). Name clash with `System.Threading.Tasks.Task`: see Important gotchas.
- Reorder uses a **full rewrite**: `TaskSql.Reorder` sets each row's `priority` to its 1-based position via `unnest($2::bigint[]) WITH ORDINALITY` (the page sends the reordered id list). Simple and correct at household scale; O(N) per move (fine here). Fractional indexing would be the O(1) alternative if this ever needed scale.

### Web Push (web-only)

- **Feature gate:** registered only when `Push:Vapid:PublicKey` **and** `Push:Vapid:PrivateKey` are set (`PushOptions`/`VapidOptions` in Core `Configuration/Options.cs`; compose: `Push__Vapid__*` from `.env` `VAPID_PUBLIC_KEY`/`VAPID_PRIVATE_KEY`/`VAPID_SUBJECT`, optional). Generate once with `dotnet run tools/generate-vapid-keys.cs` — rotating keys invalidates all subscriptions. When the keys are set, a missing/invalid `Push:Vapid:Subject` (must start with `mailto:` or `https:`) stops the app **at boot** with a clear message (same fail-fast policy as the JWT key). Malformed keys still surface only when `PushSender` is first resolved. Disabled ⇒ no `PushSender`/`PushRepository`/`ReminderJob`, and `PushToggle` renders nothing (resolve via `GetService`).
- **Subscribe:** `Components/Layout/PushToggle.razor` (interactive island in the static `MainLayout`) + `wwwroot/push.js`. **Clicks are handled in JS** (`pushInterop.init` + `[JSInvokable]` callbacks `Subscribed`/`Unsubscribed`/`StateChanged`/`Failed`), not Blazor — `Notification.requestPermission()` needs live user activation, which a Blazor Server round trip loses. Interop failures must not kill the circuit (caught → "Notifications not supported"). `Subscribed` validates every subscription (host allowlist, key lengths, per-user cap) before upserting on `endpoint` — see @HomeDutiesAssistant.Web/Components/Layout/PushToggle.razor and @HomeDutiesAssistant.Web/wwwroot/push.js; never log key material. The user id is looked up by name (the JWT has no id claim).
- **Send:** `Jobs/ReminderJob.cs`, cron `0 0 8,14,20 * * ?` (08:00, 14:00, 20:00, hard-coded in `Program.cs`) in `Push:TimeZone` (default Europe/Warsaw), **no `StartNow`**. No sent-log: each run re-sends every matching duty, so a duty is pushed up to 3× on each of its reminder days. Stateless: **duties only** (tasks are never reminded) due today or today+`Push:LeadDays` → one push per duty per home subscription via `Services/PushSender.cs` (`Lib.Net.Http.WebPush`). 404/410 deletes the subscription (a failed delete is logged and skipped). Each home is processed in its own try/catch, so one home's failure is logged with its `HomeId` and the run continues. Payload `{title, body, url: "/", tag: "duty-{id}"}` (chat — the one page every role can open); `wwwroot/sw.js` shows it with `tag` + `renotify: true` (the on-day reminder replaces the early one but still alerts) and opens `url` on click.
- **PWA:** `wwwroot/manifest.webmanifest` + `icon-192/512.png`, linked from `App.razor` (iOS only allows push once installed to the Home Screen).
- **Limitations:** payloads are English only; logout doesn't unsubscribe (a shared device keeps getting the home's reminders until "Disable"); a run missed while the app is down isn't caught up; the web container needs outbound internet to reach browser push services.

### Authentication, roles & registration (web only)

Auth is a **JWT in an HttpOnly cookie** (`HomeDutiesAssistant.Auth`) — no server session. `JwtTokenService.Create(userName, role, homeId?)` mints an HS256 token with `name` + single `role` + optional `home` claim; login/registration write it to the cookie (`HttpOnly`, `SameSite=Strict`, `Secure` when HTTPS). The `JwtBearer` scheme reads it from the cookie (`OnMessageReceived`); challenge → `/login`, forbidden → `/denied`. Logout is `POST /auth/logout`.

- **`CookieJwtAuthenticationStateProvider`** bridges SSR/prerender (validates the cookie via `HttpContext`) and the interactive circuit (restores the principal from `PersistentComponentState`, so the `home` claim survives).
- **Roles** (`Core/Models/Roles.cs`): hierarchical `Read ⊂ Manage ⊂ HomeAdmin ⊂ Admin` (each user holds exactly one role; policies accept that role plus any higher one). `Read`/`Manage`/`HomeAdmin` act within the user's own home; **`Admin` is the global super-admin** (all homes/users). Policies in `AuthorizationPolicies` + `Program.cs`: `CanRead`, `CanManage`, **`CanAdminHome`** (`HomeAdmin`+`Admin` — own-home member management, gates `/manage/users`), `CanAdmin` (`Admin` only — global, gates `/manage/homes`). Own-home scoping is enforced in the pages/services, not by the policy.
- **Identity**: `ApplicationUser` lives in `HomeDutiesAssistant.Web.Models`; `ApplicationDbContext : IdentityDbContext<ApplicationUser>` uses `EFCore.NamingConventions` (snake_case) **and `HasDefaultSchema("identity")`**. Registered via `AddIdentityCore` (min password length 8, non-alphanumeric not required, `RequireUniqueEmail=false`; usernames are still unique — `CreateAsync` rejects duplicates). There are **no EF migrations and no `DesignTimeDbContextFactory`** — schema comes entirely from `db/init` (see Database schema above).
- **Account confirmation** (stops account/home spam): founder registration is gated, and a **configured SMTP host (`Smtp:Host`)** picks the mechanism — `EmailSender` (+ `SmtpOptions`) is registered **only when `Smtp:Host` is non-empty** (keyed off Host, not mere section presence, so a stray empty `Smtp__Password` env var can't flip modes), so callers resolve it via `IServiceProvider.GetService<EmailSender>()` (null ⇒ approval mode). **Email mode**: `/register` sends a confirmation link, confirmed at `/confirm`. **Approval mode** (no SMTP host): an `Admin` clicks **Approve** on `/manage/users`. Both flip Identity's `email_confirmed`; **login is blocked until it's true**. Confirmation gates **only home founding** — members an admin adds are created confirmed, and the seeded `admin` is `email_confirmed = TRUE`. SMTP uses built-in `System.Net.Mail` (SSL always on); no new package.
- **`Auth.Jwt.SigningKey`** must be ≥ 32 bytes; `JwtTokenService` throws otherwise and `Program.cs` hard-fails in Production if missing. Supply via `Auth__Jwt__SigningKey` (compose reads `JWT_SIGNING_KEY` from `.env`).

### Deployment (self-hosted stack)

Services, ports and secrets: see @docker-compose.yml, @.env.example and README "Self-hosting". Non-obvious points: the web reaches Ollama **outside** the stack at `host.docker.internal:11434` (host Ollama must listen on `0.0.0.0`); the web container is only `expose`d, never published; the `Dockerfile` does `dotnet publish` in one step (a split restore breaks Blazor's static-web-asset processing).

## Hybrid retrieval (the non-obvious part)

Formula, signals and weights: see @README.md ("Hybrid retrieval"); defaults in `RagOptions`. Project rule: `DutyRepository.SearchAsync` is **scoped to a home** — `WHERE home_id = $7` must stay in both CTEs and the outer query.
<!-- BEGIN @przeprogramowani/10x-cli -->

## 10xDevs AI Toolkit — Moduł 1, Lekcja 2

Wybierz starter i stos dla PRD, który napisałeś w Lekcji 1, z **łańcuchem stosu**:

```
(/10x-init  →  /10x-shape  →  /10x-prd)  →  /10x-tech-stack-selector  →  (bootstrapper)
```

Łańcuch PRD pochodzi z Lekcji 1 (został ponownie uwzględniony w tej lekcji, aby można było poprawić PRD w trakcie pracy). `/10x-tech-stack-selector` jest głównym tematem lekcji; `/10x-bootstrapper` to następne ogniwo, omawiane w Lekcji 3.

### Router zadań — Od czego zacząć

| Umiejętność | Użyj jej, gdy |
| --- | --- |
| **Wybór stosu (temat lekcji)** | |
| `/10x-tech-stack-selector` | Masz PRD w `context/foundation/prd.md` i musisz wybrać starter. Rozpoczyna od wyraźnego wyboru (przyjmij zalecaną domyślną opcję dla swojej komórki `(product_type, language_family)` albo zaprojektuj własną), przechodzi przez zestaw pytań uzupełniających, gdy projektujesz własną opcję, stosuje cztery przyjazne agentom bramki jakości, analizuje rejestr starterów uwzględniający język i zapisuje `context/foundation/tech-stack.md`. Opcjonalny argument `[path-to-prd]` pozwala wskazać niestandardową lokalizację PRD (np. `/10x-tech-stack-selector @context/foundation/prd-v2.md`); bez niego umiejętność domyślnie używa `context/foundation/prd.md`. Użyj PO `/10x-prd`, PRZED `/10x-bootstrapper`. |
| **W razie potrzeby uruchom ponownie etap wcześniejszy** | |
| `/10x-init` / `/10x-shape` / `/10x-prd` | Dołączone, aby można było poprawić PRD w trakcie pracy. Jeśli `/10x-tech-stack-selector` ujawni lukę (np. Wymaganie Funkcjonalne wymuszające funkcję, której nie zawiera rekomendowany starter), uruchom ponownie `/10x-prd`, aby zmienić PRD przed wyborem stosu. |

### Jak łańcuch przekazuje dalej

- `/10x-tech-stack-selector` odczytuje frontmatter `context/foundation/prd.md` (`product_type`, `target_scale`, `timeline_budget`) jako priory. Jeśli PRD nie istnieje, odmawia, podając jednolinijkowe przekierowanie do `/10x-shape` — bez wbudowanego awaryjnego mini-PRD.
- Umiejętność zapisuje `context/foundation/tech-stack.md` z frontmatter zawierającym 4 klucze (`starter_id`, `package_manager`, `project_name`, `hints`) oraz jedn akapit w treści `## Why this stack`. Przekazanie jest celowo minimalne — bootstrapper nie analizuje uzasadnienia, a jedynie pola.
- `/10x-bootstrapper` (Lekcja 3) odczytuje `tech-stack.md` i rejestr, aby utworzyć szkielet projektu.

### Co rejestruje tech-stack-selector (a czego NIE rejestruje)

- **Rejestrowane**: wybór startera (w formacie rejestru), rodzina języków, menedżer pakietów (otwarty ciąg znaków dla danego ekosystemu — `pnpm`, `uv`, `bundle`, `cargo` itd.), wielkość zespołu, cel wdrożenia (wybierany z `deployment_defaults` wybranego startera), dostawca CI/CD + przepływ, pewność bootstrappera (`verified | first-class | best-effort`), obrana ścieżka (standard | custom), odpowiedzi z autoweryfikacji (ścieżka niestandardowa), nadpisanie jakości (ustawiane, gdy użytkownik kontynuuje ze starterem, który nie przeszedł ≥1 przyjaznej agentom bramki), flagi funkcji (auth/payments/realtime/AI/background-jobs).
- **NIE rejestrowane (celowo)**: strategiczny plan testów, strategiczny plan wdrożenia, strategiczne decyzje implementacyjne. Są one dalszym etapem po wyborze stosu — kwestią przyszłej technicznej roadmapy, jeszcze nieplanowaną. Tech-stack-selector odpowiada za wybory testowania/wdrażania/CI w kształcie frameworka, ponieważ są one nierozerwalne z wyborem stosu; odroczona zostaje *warstwa strategiczna* („stosujemy TDD na powierzchni X”, „środowisko podglądowe dla każdego PR”).

### Wybór początkowy (kluczowy)

Pierwsze pytanie jest wyraźnym wyborem — nigdy niejawnym. Umiejętność od razu wskazuje zalecany starter dla Twojej komórki `(product_type, language_family)` i prosi o wyraźne potwierdzenie:

- **Ścieżka standardowa** — zaakceptuj zalecaną opcję domyślną. Umiejętność pomija audyt funkcji, profil zespołu, preferencje technologiczne i pytania o wariant frameworka; zadaje jedynie pytania dotyczące wdrożenia, CI/CD i nazwy projektu. Przekazanie rejestruje `path_taken: standard` w `hints`.
- **Ścieżka niestandardowa** — zaprojektuj własną opcję. Umiejętność przechodzi przez pełny zestaw pytań uzupełniających (audyt funkcji, profil zespołu, preferencje technologiczne, wdrożenie, CI/CD, wariant frameworka), zagłębia się w pytanie o runner testów tylko wtedy, gdy wybrany starter pozostawia to niejednoznaczne, i kończy 5-punktową autoweryfikacją gotowości (z lekcji przygotowawczej 4.1) przed zatwierdzeniem. Przekazanie rejestruje `path_taken: custom` i wypełnia `self_check_answers`.

Mapa zalecanych domyślnych opcji dla każdej komórki obsługuje wiele języków: web/JS i saas/JS oba → 10x-astro-starter (starter oznaczony marką 10x ma pierwszeństwo, gdy konkuruje w komórce JS); api/JS → hono; api/Python → fastapi; web/Python → django; web/Ruby → rails; api/Go → go; api/Rust → axum; mobile/Dart → flutter; desktop/Rust → tauri; itd. Komórki bez zweryfikowanej opcji domyślnej mają wartość `<none>` i wymuszają ścieżkę niestandardową.

### Bramki jakości (kryteria przyjazne agentom)

Każda karta startera zawiera cztery wartości logiczne, według których LLM filtruje:

1. **Typowany** — jawne typy/schematy, na podstawie których agent może wnioskować bez uruchamiania programu.
2. **Oparty na konwencjach** — silne założenia dotyczące układu, routingu i konfiguracji.
3. **Popularny w danych treningowych** — oceniany *dla każdej rodziny języków*, a nie globalnie (Django jest popularne w danych treningowych Pythona; Spring w Javie; itd.).
4. **Dobrze udokumentowany** — aktualna, przypięta do wersji dokumentacja, do której można linkować.

Kandydaci, którzy nie przejdą którejkolwiek bramki, są wykluczani ze zbioru rekomendacji bez dodatkowego zapytania. Jeśli wyraźnie wskażesz jako preferencję starter, który nie przeszedł bramki, umiejętność zakwestionuje ten wybór — przedstawiając najsilniejszą alternatywę o wyższych kryteriach ORAZ ścieżkę kompensacyjną (instrukcje CLAUDE.md uzupełniające braki) — i poprosi o potwierdzenie lub zmianę kierunku. Potwierdzenie wyboru o znanych trudnościach rejestruje nadpisanie w przekazaniu, aby bootstrapper mógł się dostosować.

### Pewność bootstrappera

Każda rekomendacja przedstawia `bootstrapper_confidence` dosłownie — nigdy nie jest ono po cichu pomijane:

- **`verified`** — bootstrapper został uruchomiony end-to-end na tym stosie; tworzenie szkieletu będzie płynne.
- **`first-class`** — zarejestrowany z prawidłowym CLI, powinien działać, ale nie został przetestowany w boju; oczekuj w większości płynnego tworzenia szkieletu z okazjonalnymi krokami ręcznymi.
- **`best-effort`** — ograniczone wsparcie; prawdopodobne kroki ręczne; oczekuj trudności (a generowanie CLAUDE.md przez bootstrapper kompensuje je dodatkowym kontekstem specyficznym dla ekosystemu).

To uprzedzenie przed uruchomieniem `/10x-bootstrapper`, abyś wiedział, czego się spodziewać.

### Ścieżki foundation używane przez tę lekcję

- `context/foundation/prd.md` — wejście (z Lekcji 1)
- `context/foundation/tech-stack.md` — wyjście (przekazanie łańcucha)
- `context/foundation/lessons.md` — powtarzające się reguły i pułapki
- `docs/reference/contract-surfaces.md` — rejestr kluczowych nazw

### Uniwersalny język

Dostarczona umiejętność nie zawiera odniesień do 10xDevs / kohort / certyfikacji. Rejestr zalecanych opcji domyślnych obsługuje wiele języków (JS, Python, Ruby, Java, Go, Rust, PHP, .NET, Dart), a kohortowy `10x-astro-starter` jest jedną kartą w komórce JS+web — nie „tą” zalecaną ścieżką dla wszystkich.

Umiejętności nie mogą zapisywać w `context/archive/`. Zarchiwizowane zmiany są niezmienne; jeśli rozstrzygnięta ścieżka docelowa zaczyna się od `context/archive/`, przerwij z komunikatem: "Ta zmiana jest zarchiwizowana. Zamiast tego otwórz nową zmianę za pomocą `/10x-new`."

<!-- END @przeprogramowani/10x-cli -->
