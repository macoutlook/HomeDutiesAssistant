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
- Ollama must be up at `http://localhost:11434` with `qwen2.5:7b` and `nomic-embed-text` pulled.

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

## 10xDevs AI Toolkit — Moduł 1, Lekcja 5

Wybierz platformę wdrożeniową i wdroż na produkcję za pomocą **łańcucha infra**:

```
(/10x-init  →  /10x-shape  →  /10x-prd  →  /10x-tech-stack-selector  →  /10x-bootstrapper  →  /10x-agents-md  →  /10x-rule-review  →  /10x-lesson)  →  /10x-infra-research  →  Plan Mode deploy
```

Pełny łańcuch Modułu 1 obejmuje rezultaty z Lekcji 1–4 (uwzględnione ponownie, aby można było poprawić dowolny wcześniejszy kontrakt w trakcie pracy). `/10x-infra-research` jest głównym tematem lekcji; sam krok wdrożenia używa wbudowanego **Plan Mode** hosta, a nie dedykowanej umiejętności — to artefakt (`context/deployment/deploy-plan.md`) jest przekazywany dalej.

### Router zadań — od czego zacząć

| Umiejętność | Użyj jej, gdy |
| --- | --- |
| **Infrastruktura (temat lekcji)** | |
| `/10x-infra-research [path-to-tech-stack-or-prd]` | Masz `context/foundation/tech-stack.md` (a najlepiej także `prd.md`) i musisz wybrać platformę wdrożeniową dla MVP. Umiejętność ładuje stack jako twarde ograniczenie, przeprowadza 5-pytaniowy wywiad z deweloperem (trwałe połączenia, wrażliwość na koszty, istniejąca znajomość, zasięg globalny, preferencja współlokalizacji), uruchamia równoległe badania subagentów dla sześciu kandydujących platform, ocenia je jako Pass/Partial/Fail według pięciu kryteriów przyjaznych agentom z `references/agent-friendly-criteria.md`, wybiera trzy najlepsze i przeprowadza kontrolę antybiasową lidera z trzech perspektyw (adwokat diabła, pre-mortem, niewiadome niewiadome), zanim zapisze `context/foundation/infrastructure.md`. Użyj PO `/10x-tech-stack-selector`, PRZED `/10x-implement`. |
| **Wdrożenie (wbudowane w hosta, nie jest umiejętnością)** | |
| Plan Mode deploy | Masz `infrastructure.md` + `tech-stack.md` i chcesz, aby plan tylko do odczytu został sprawdzony, zanim jakakolwiek zmiana trafi na platformę. Aktywuj tryb planowania hosta (Claude Code: `Shift+Tab` przełącza default → auto-accept → plan; IDE: dedykowany przycisk) za pomocą promptu „Wykonajmy pierwsze wdrożenie w oparciu o `@infrastructure.md`, zgodnie ze stackiem z `@tech-stack.md`”. Przeczytaj plan, zażądaj poprawek, zatwierdź go, a następnie pozwól agentowi wykonać działania. Zatwierdzony plan jest zachowywany w `context/deployment/deploy-plan.md`, aby planowanie kamieni milowych w kolejnej lekcji mogło odwołać się do tego, co zostało już wdrożone i które sekrety są już podłączone. |
| **W razie potrzeby uruchom ponownie poprzedni etap** | |
| `/10x-init` / `/10x-shape` / `/10x-prd` / `/10x-tech-stack-selector` / `/10x-bootstrapper` / `/10x-agents-md` / `/10x-rule-review` / `/10x-lesson` / `/10x-stack-assess` / `/10x-health-check` | Zebrane razem, aby można było poprawić dowolny wcześniejszy kontrakt w trakcie pracy. Jeśli kontrola antybiasowa wymusi zmianę platformy, która wpływa na decyzję ukształtowaną przez stack (np. „ta DB nie pasuje do żadnej platformy, którą zaakceptowalibyśmy”), uruchom ponownie `/10x-tech-stack-selector`, aby zachować zgodność `tech-stack.md` i `infrastructure.md`. |

### Jak łańcuch przekazuje pracę dalej

- `/10x-infra-research` odczytuje `context/foundation/tech-stack.md` (język, framework, runtime, baza danych) jako **twarde ograniczenia** — platformy, które nie obsługują stacka, są odrzucane przed oceną. Odczytuje także `context/foundation/prd.md` (skala, opóźnienia, oczekiwania dotyczące dostępności) jako **miękkie wagi** podczas oceniania. Oba wejścia są opcjonalne, ale zdecydowanie zalecane; bez nich umiejętność działa dalej, lecz wyświetla ostrzeżenie.
- Umiejętność zapisuje `context/foundation/infrastructure.md` jako trzeci kontrakt fundamentowy: frontmatter (`project`, `researched_at`, `recommended_platform`, `runner_up`, `context_type`, `tech_stack`) oraz treść obejmującą rekomendację, pełne porównanie platform z macierzą ocen, ustalenia antybiasowe, model operacyjny (preview / secrets / rollback / approval / logs) i rejestr ryzyk wiążący każdy wpis z perspektywą, która go ujawniła. W przypadku kolizji umiejętność pyta: nadpisać, zapisać jako `infrastructure-v2.md` czy przerwać.
- Plan Mode odczytuje razem `infrastructure.md` i `tech-stack.md`. Agent generuje plan krok po kroku obejmujący zautomatyzowane kroki, za które odpowiada, ręczne bramki konfiguracji (utworzenie konta, konfiguracja sekretów), dokładne komendy wdrożeniowe (komendy Pages i Workers NIE są wymienne w Cloudflare — plan musi to określać) oraz kroki weryfikacji. Plan jest odrzucany/edytowany, dopóki nie będzie poprawny; dopiero wtedy Plan Mode kończy działanie i rozpoczyna się wykonanie. Zatwierdzony plan trafia do `context/deployment/deploy-plan.md` i jest wykorzystywany dalej przez umiejętności planowania kamieni milowych jako źródło prawdy dla „tego, co jest już wdrożone”.

### Co przechwytują umiejętności tej lekcji (a czego NIE)

- **`/10x-infra-research` przechwytuje**: shortlistę platform ocenionych według pięciu kryteriów przyjaznych agentom (jakość CLI, stopień zarządzania/serverless, dokumentacja czytelna dla agenta, stabilne/skryptowalne API wdrożeniowe, MCP lub integracja agentowa pierwszej klasy), trzy wyniki kontroli antybiasowej lidera (ponumerowane słabości, 150–200-słowowa narracja porażki, 3–5 niewiadomych niewiadomych), model operacyjny z jedną konkretną odpowiedzią dla każdej osi (nie kategoriami) oraz rejestr ryzyk, w którym każdy wiersz wskazuje źródłową perspektywę (`Devil's advocate` / `Pre-mortem` / `Unknown unknowns` / `Research finding`). Status każdej funkcji niebędącej GA jest przechwytywany inline (`beta` / `preview` / `region-limited` / `deprecated`) wraz z datą sprawdzenia statusu.
- **`/10x-infra-research` NIE** buduje obrazów Docker ani nie pisze Dockerfile'ów, nie konfiguruje potoków CI/CD ani nie planuje poza zakresem MVP (multi-region HA jest wyraźnie poza zakresem). NIE podejmuje decyzji za Ciebie — użytkownik akceptuje, zamienia na runner-up albo przerywa po kontroli, a decyzja ta jest zapisywana w wyniku.
- **Plan Mode** przechwytuje: wyraźną bramkę człowieka między „agent ma plan” a „agent modyfikuje produkcję”. Artefakt (`deploy-plan.md`) jest ścieżką audytową dla „tego, co miało się wydarzyć”, gdy rzeczywiste wykonanie pójdzie źle. Plan Mode NIE zastępuje `/10x-infra-research` (decyzja o platformie musi być już podjęta — Plan Mode planuje wdrożenie, nie wybiera miejsca wdrożenia).

### Pięć kryteriów przyjaznych agentom (i dlaczego są nośne)

Kryteria tworzące macierz ocen `/10x-infra-research` nie są ogólnymi osiami „dobrej platformy” — są to konkretne cechy określające, czy agent może obsługiwać tę platformę z sesji bez prowadzenia go za rękę:

1. **CLI-first** — każda rutynowa operacja ma udokumentowaną komendę; agent nie musi klikać w panelu.
2. **Managed / serverless** — mniej ruchomych elementów oznacza mniej sposobów, w jakie agent (lub Ty) może zepsuć coś, czym platforma miała się zajmować.
3. **Agent-readable docs** — dokumentacja markdown / `llms.txt` / hostowana na GitHubie, którą agent może pobrać i sparsować, a nie strony marketingowe renderowane przez JS.
4. **Stable, scriptable deploy API** — przewidywalne kody wyjścia, ustrukturyzowany output, brak interaktywnych promptów w trakcie wdrożenia.
5. **MCP server or first-class agent integration** — bonus, nie wymóg. Samo CLI wystarcza dla MVP; MCP zyskuje na znaczeniu, gdy agent wykonuje dziesiątki ustrukturyzowanych zapytań względem stanu produkcyjnego.

Twarde filtry są stosowane przed ocenianiem (wymóg trwałego połączenia odrzuca Netlify/Vercel obsługujące wyłącznie serverless; niezgodność runtime stacka całkowicie odrzuca platformę). Odpowiedzi z wywiadu później zmieniają wagi kryteriów — wrażliwość na koszty karze drogie poziomy bazowe, znajomość rozstrzyga remisy, preferencja zasięgu globalnego faworyzuje platformy edge-native, a preferencja współlokalizacji faworyzuje zintegrowane bazy danych.

### Antybias jako dyscyplina decyzyjna (nie teatr)

Każda rozmowa badawcza z LLM ma wbudowane przechylenie w stronę tego, co użytkownik już zasygnalizował. `/10x-infra-research` uruchamia trzy ustrukturyzowane perspektywy wobec lidera PRZED zapisaniem pliku, a nie po:

- **Devil's advocate** — *znajdź słabości, ukryte koszty i tryby awarii specyficzne dla wdrażania `<this stack>` na `<this platform>`*. Wynikiem jest ponumerowana lista 3–5 konkretów, a nie kategorii.
- **Pre-mortem** — *sześć miesięcy później ta decyzja okazała się kompletną katastrofą; przeanalizuj założenia i niedoszacowane ryzyka, które do tego doprowadziły*. Wynikiem jest narracja o długości 150–200 słów; narracje ujawniają konkretne kształty porażki, które ukrywają abstrakcyjne listy ryzyk.
- **Unknown unknowns** — *co jest prawdą o tej kombinacji, czego strona marketingowa i dokumentacja nie czynią oczywistym?* Wynikiem jest 3–5 nieoczywistych ryzyk.

Po kontroli użytkownik ma trzy rzeczywiste opcje: **kontynuować z liderem i włączyć ryzyka do rejestru**, **zamienić na runner-up** (i ponownie przeprowadzić kontrolę dla nowego lidera) albo **zamienić na trzecie miejsce**. Trzecia opcja zdarza się rzadko; jeśli nigdy nie występuje w wielu uruchomieniach, kontrola zdegradowała się do rytuału i należy ją przepisać.

Dwie dodatkowe techniki (nie wymagają umiejętności, surowe prompty) należą do tego samego zestawu narzędzi: zmuszenie modelu do porównania trzech alternatyw w tabeli markdown (struktura jest lepsza niż „ta sama odpowiedź innymi słowami”) oraz rotacja ról (ta sama decyzja oczami frontend developera, osoby od bezpieczeństwa i właściciela kosztów — ujawnij koszt, który ponosi każda rola, i zaproponuj alternatywy, jeśli któraś z nich się waha).

### CLI kontra MCP dla operacyjności live-infra

Po wdrożeniu agent potrzebuje sposobu komunikacji z działającą platformą. Dwie ścieżki, uzupełniające się, a nie konkurujące:

- **CLI** (`wrangler`, `flyctl`, `vercel`, `gh`) — jawne i audytowalne, output pozostaje w terminalu, bezpieczniejsze ustawienia domyślne dla nieodwracalnych działań (np. `netlify deploy` domyślnie tworzy draft; należy przekazać `--prod`). Najlepsze dla MVP: minimalna konfiguracja, niski koszt kontekstu (brak wstępnie załadowanych schematów narzędzi), a agent musi znać komendę (w czym pomaga umiejętność per narzędzie).
- **MCP** — dedykowany serwer udostępniający ustrukturyzowane narzędzia ze schematami (`pages_deployments_list` itp.). Każdy podłączony serwer MCP dodaje definicje narzędzi do okna kontekstowego, więc koszt kumuluje się między serwerami. Zyskuje na znaczeniu, gdy agent wykonuje wiele zapytań typu discovery względem stanu produkcyjnego (logi, różnice wdrożeń), a ustrukturyzowany JSON jest lepszy niż parsowanie outputu CLI.

Rozsądne ustawienie domyślne: zacznij od CLI, dodaj MCP, gdy zauważysz powtarzalny wzorzec przechodzenia przez `--help`, który agent musi wykonywać, aby odpowiedzieć na określoną klasę pytań. Ujęcie Anthropic w [building-agents-that-reach-production](https://claude.com/blog/building-agents-that-reach-production-systems-with-mcp) brzmi: „API, CLI i MCP to trzy uzupełniające się ścieżki” — wybieraj według zadania, nie według hype'u.

### Granica dostępu do produkcji (minimalne uprawnienia, człowiek przy nieodwracalnych działaniach)

Zarówno CLI, jak i MCP mogą dać agentowi bezpośredni dostęp do produkcji. Lekcja ustawia domyślną postawę:

- **Tokeny są ograniczone zakresem, nie są kluczami głównymi.** W Cloudflare: token API ograniczony do Pages lub Workers dla jednego projektu, bez DNS, bez Workers Secrets dla niepowiązanych projektów, bez rozliczeń. Odpowiednik AWS / GCP: ograniczona rola IAM z `console-only-user` lub dostępem tylko do odczytu na produkcji, pełnym dostępem na stagingu.
- **Tokeny znajdują się w zmiennych env, a nie w `.mcp.json` commitowanym do repo.** Agent pobiera je przez serwer MCP lub wykrywanie env przez CLI, a nie przez plaintext w rozmowie.
- **Destrukcyjne działania wykonuje wyłącznie człowiek.** Usunięcie bazy danych, rotacja głównego sekretu, skasowanie projektu — są to operacje wykonywane ręcznie w panelu, nawet jeśli agent je sugeruje. Ręczne kliknięcie kosztuje 30 sekund; sprzątanie po automatycznym błędzie kosztuje godziny.

To jest postawa dla MVP. W miarę dojrzewania projektu naturalna ewolucja wygląda tak: staging otrzymuje pełny dostęp agenta, a produkcja staje się tylko do odczytu — co omawiają późniejsze moduły.

### Ścieżki fundamentowe używane przez tę lekcję

- `context/foundation/tech-stack.md` — wejście (przekazanie z Lekcji 2, twarde ograniczenia)
- `context/foundation/prd.md` — wejście (przekazanie z Lekcji 1, miękkie wagi)
- `context/foundation/infrastructure.md` — wyjście (trzeci kontrakt fundamentowy)
- `context/deployment/deploy-plan.md` — wyjście Plan Mode deploy (ścieżka audytowa „tego, co miało się wydarzyć”)
- `context/foundation/lessons.md` — powtarzające się zasady i pułapki (użyj `/10x-lesson` z Lekcji 4, jeśli podczas badań lub wdrożenia zauważysz klasę błędu agenta)
- `docs/reference/contract-surfaces.md` — rejestr nazw nośnych

### Uniwersalny język

Dostarczona umiejętność nie zawiera odniesień do 10xDevs / cohort / certification. Lista kandydatów na platformy (Cloudflare, Vercel, Netlify, Fly.io, Railway, Render) jest punktem wyjścia dla badań, a nie zbiorem rekomendacji — nośny jest potok scoring + interview + cross-check, a platformę nieobecną na domyślnej liście można dodać przez rozszerzenie kroku badawczego. Pięć kryteriów przyjaznych agentom to rzeczywisty rdzeń artefaktu; `/10x-infra-research` ponownie odczytuje je z `references/agent-friendly-criteria.md`, aby ewoluowały wraz z platformami.

Umiejętności nie mogą zapisywać do `context/archive/`. Zarchiwizowane zmiany są niezmienne; jeśli rozwiązana ścieżka docelowa zaczyna się od `context/archive/`, przerwij z komunikatem: „This change is archived. Open a new change with `/10x-new` instead.”

<!-- END @przeprogramowani/10x-cli -->
