# {{Service}}: instructions for coding agents

This service is generated and kept in sync by [Stratum](https://github.com/) {{StratumVersion}} from `stratum.json`.
Read this before changing code: some files belong to Stratum and are rewritten on every change.

## What belongs to Stratum and what to you

- `*.g.cs` files and `stratum.json` are generated. **Never edit them**: Stratum overwrites them (and warns when one was
  edited by hand). To change entities, properties, enums, list item types, value objects, operations, features, messaging or
  subscriptions, use the `stratum` CLI (or Stratum Studio / the `stratum mcp` server), not the generated code.
- Files without `.g` are yours (created once, never touched again): partial classes such as `Order.cs` and
  `OrderEndpoints.cs`, event handlers and `Program.cs`. Put custom code there, extending the generated partial classes
  and partial methods.
<!-- @stratum:if cleanDdd -->
- Also yours: `Order.Cancel.cs` and the like (the rule of each operation of the aggregate) and the repositories.
<!-- @stratum:end -->
- Also yours: `ValueObjects/Money.cs` and the like, the behavior of each value object (methods that return a new value)
  and its own rules (`partial void Check()`, throwing `DomainException`). Its fields come from `stratum.json`.
- `src/{{Service}}.Api/{{Service}}.Api.http` is regenerated while nobody edits it.

## Specification and user stories (`docs/`, in Spanish)

If the service has a `docs/` folder (`stratum spec` creates it), read it before implementing behavior:

- `docs/especificacion.g.md`: what the service does, generated from `stratum.json` (entities and their rules, API and
  responses, operations, events it publishes and listens to). Stratum keeps it up to date; never edit it.
- `docs/contexto.md`: purpose, roles and glossary. Yours.
- `docs/historias/*.md`: one user story per entity, operation and subscription, with acceptance criteria in Gherkin.
  Yours: complete what is marked «por completar» (ask the user, don't invent business rules), implement each rule where
  the story says, and add one test per scenario.
- Spec-driven: `stratum story show <ID>` gives a story's four steps (its gaps, the model commands of its `## Modelo`,
  the tasks still to write, which scenarios have a test). Put model changes the story needs as stratum commands in its
  `## Modelo` and apply them with `stratum story plan <ID> --apply`; mark each scenario's test with
  `[Trait("Escenario", "<ID> · <scenario title>")]` and check it with `stratum story check <ID> --run`.
- Changes of the system (`docs/cambios/<ID>/`, at the system's folder): `propuesta.md`, `requisitos.md` (one
  `## R1 · title` per requirement with its `**Servicio:**` and Gherkin scenarios), `diseno.md` (stratum commands under
  `### <service>`) and `tareas.md`. Read one with `stratum change show <ID>`, apply its design with
  `stratum change plan <ID> --apply`, check it with `stratum change check <ID> --run`. Never archive a change unless the
  user asks (`stratum change archive`).

## Useful commands

```bash
stratum entity list                                   # entities, properties and operations
stratum entity update Order --props "Number:string, Items:OrderItem[]"   # full list: missing ones are removed
stratum enum add OrderStatus --values "Draft, Paid"
stratum type add OrderItem --props "ProductId:guid, Quantity:int"
stratum valueobject add Money --props "Currency:string, Value:decimal"   # then "Price:Money", "Money?" or "Money[]"
stratum rule set Order.Number --max-length 20 --pattern "^[A-Z0-9-]+$" --example ORD-1   # validation (400, domain, column)
stratum replica add ../customers Customer --fields "Name"   # local copy of another service's entity, kept up to date by its events
<!-- @stratum:if cleanDdd -->
stratum entity operation add Order Cancel --params "Reason:string"
stratum entity lifecycle Order --state Status --transition "Cancel: Draft, Paid -> Cancelled"   # state machine: 422 outside those states
<!-- @stratum:end -->
<!-- @stratum:if migrations -->
stratum migration review                              # after "dotnet ef migrations add": fixes renames, warns about data loss
stratum migration undo [--revert]                     # undo the newest migration (asks the system database, not localhost:5432)
<!-- @stratum:end -->
```

<!-- @stratum:if mongodb -->
Every command accepts `--dry-run` to see the plan first. The database is MongoDB: there are no migrations. When a change affects
documents that already exist (a new required field, a rename), the plan prints the `updateMany` to run before starting this version.
Two entities can't share the same value object instance: copy it (`price with { }`).
<!-- @stratum:else -->
Every command accepts `--dry-run` to see the plan first. After changing the model, create an EF Core migration.
<!-- @stratum:end -->

## Architecture

<!-- @stratum:if cleanDdd -->
Clean Architecture + DDD: `Api → Application → Domain`, `Infrastructure → Application`.

- Business rules live in the aggregate (`src/{{Service}}.Domain`): throw `DomainException` for a broken rule (the API
  answers 422). Implement `EnsureInvariants` in the aggregate's own partial file for rules checked on every change.
- Use cases are commands/queries with handlers in `src/{{Service}}.Application`; endpoints only translate HTTP.
- Persistence goes through repositories and `IUnitOfWork`; domain events are dispatched after saving.
<!-- @stratum:else -->
Vertical slices: each feature (`src/{{Service}}.Api/Features/<Entities>`) has its entity, EF configuration,
contracts and endpoints together. Endpoints use the `DbContext` directly: there is no service layer on purpose.
Keep new endpoints in the feature's own `<Entity>Endpoints.cs`.
<!-- @stratum:end -->

## Conventions (keep them in your code)

- Minimal APIs with `TypedResults` and explicit `Results<…>` return types; `CancellationToken` on every endpoint,
  forwarded to every async call. POST answers 201 with `Location`, PUT 204, DELETE 204, unknown id 404.
- Request/response DTOs are `sealed record`s, separate from the stored types; validation with DataAnnotations
  (`AddValidation()` → 400 ProblemDetails). Errors are RFC 7807 ProblemDetails.
- `DateTimeOffset` for dates with time; enums travel and are stored as text.
- EF Core: `AsNoTracking()` for reads, no lazy loading, migrations (never seed in `Program.cs`).
- Integration events go through the outbox (`IEventBus.PublishAsync` before `SaveChangesAsync`): never call the broker directly.
<!-- @stratum:if cache -->
- Cache (`stratum cache`): the generated GET endpoints read through `EntityCache`, and EF Core's `SaveChanges` forgets
  the cached reads of what it saves. `ExecuteUpdate`/`ExecuteDelete` and raw SQL don't go through `SaveChanges`: after
  them call `cache.InvalidateAsync<Order>()` (or `InvalidateDeletedAsync<Order>(db)` after deleting). For your own reads,
  `cache.GetOrCreateAsync<Order, T>("key", ct => ..., cancellationToken)` is forgotten with Order's changes too.
<!-- @stratum:end -->
- Tests: `tests/{{Service}}.Api.Tests` (xUnit, in-memory SQLite). Add your own tests in new files or partial classes;
  one behavior per test, assert on data, not only on status codes.
  When a business rule makes the generated tests' sample fail (no overlaps, a computed price...), don't edit the `.g.cs`:
  implement `static partial void AdjustSample(ref <Entity>Request request, int sequence, bool changed)` in a partial
  `<Entity>EndpointsTests` of yours, and `partial void SeedTestData(<Service>DbContext db)` in `ApiFactory` for the rows
  your rules need (e.g. a replica row of `TestReplicas`).
- Package versions live in `Directory.Packages.props` (Central Package Management); build settings in `Directory.Build.props`
  (warnings are errors).

## Recommended skills

The .NET team's official skills ([dotnet/skills](https://github.com/dotnet/skills)) match these conventions:
`dotnet-aspnetcore` (Web API), `dotnet-data` (EF Core queries), `dotnet-test` (test quality) and `dotnet-msbuild`.
In Claude Code: `/plugin marketplace add dotnet/skills`, then `/plugin install <plugin>@dotnet-agent-skills`.
When a skill and this file disagree, this file wins (for example: no service layer in vertical slices, PUT answers 204).
