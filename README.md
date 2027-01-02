# Stratum

**Generates .NET 10 microservices, keeps them up to date, and tells you whether the whole system still holds together.**

You describe the services (entities, operations, events). Stratum writes the repetitive part, always the same way, and
leaves the business rules to you. It's a command-line tool, a visual editor in the browser and an MCP server for AI
assistants, all on the same model. When the model changes, the generated code changes with it, and your code stays.

![The event designer with the example: Orders publishes OrderConfirmed, Shipping listens](docs/img/events.png)

- **Open source**, MIT license. No account and no server: it runs on your machine, and only an AI assistant you turn on sends anything out.
- **You can leave.** `stratum eject` gives you the same system as an ordinary .NET solution, without the tool or its packages.
- **Español:** la referencia completa está en [docs/guia.md](docs/guia.md).

## Start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), and Docker to run the system (databases and Kafka).

```bash
dotnet tool install -g StratumKit.Cli

stratum new Orders -o shop/orders
stratum add entity Order --props "Number:string, Total:decimal" --path shop/orders
stratum studio --path shop          # or go on in the browser
```

**[The example](examples/shop/README.md)** is the best way to see it: two services, an event between them, a gateway and
the architecture rules, made by a short script of `stratum` commands. The smoke test runs it on every change.

## What you get

| | |
|---|---|
| **Services** | Vertical slices, or Clean Architecture with DDD: aggregates, operations, lifecycles, value objects. EF Core on PostgreSQL or SQL Server, with migrations, or on MongoDB; each service has its own |
| **API** | REST with validation, ProblemDetails, paging, search, ETag / `If-Match`, idempotency keys, OpenAPI |
| **Events** | Kafka or Azure Service Bus, with outbox, inbox, retries and dead-letter. Local copies of another service's data. Processes with several steps, time limits and what is undone (`stratum process`), and a page with the ones that are stuck |
| **Permissions** | Who can do what, per role; customers only with their own rows; what anyone can read (`stratum access`). Checked by each service, with its tests |
| **Website** | A public site for your customers, designed visually with [Lienzo](https://github.com/amondejar/lienzo-generator) over your entities, rules and permissions, served by the gateway (`stratum web`). Its first pages are proposed from those permissions (`stratum web pages`). Customers can register on their own, once their email is checked (`stratum identity registration`) |
| **System** | Aspire AppHost, gateway (YARP, optional BFF with sign-in), a React back office, or everything in one process as a modular monolith |
| **Tests** | Integration tests for every endpoint, domain tests, end-to-end scenarios against the running system |
| **Delivery** | GitHub Actions, the plan of each change as a comment in its pull request, deployment to Azure or to your own Linux server with Docker, with tested backups |

What every service does the same way (health checks, telemetry, resilience, messaging) isn't copied into each one: it comes
in the `StratumKit.*` packages, so an improvement is a new version and not a hundred edits.

## Two halves of a class

Stratum writes `Order.g.cs` and rewrites it when the model changes. `Order.cs` and `Order.Confirm.cs` are yours: it creates
them once and never touches them again.

```csharp
// Order.g.cs — Stratum's: only when the order is Placed, then your rule, then the new state.
public void PerformConfirm()
{
    if (!CanConfirm)
    {
        throw new DomainException($"Confirm needs Status Placed (it is {Status}).");
    }

    Confirm();
    Status = OrderStatus.Confirmed;
}

// Order.Confirm.cs — yours.
public partial void Confirm()
{
    if (Total > 1000) throw new DomainException("An order this large needs a phone call.");   // the API answers 422

    UpdatedAt = DateTimeOffset.UtcNow;
    Raise(new OrderConfirmed(Id));
}
```

It's ordinary C#, without a mediator, and you debug it like the rest.

## A person or an AI writes it; Stratum checks it

AI assistants write code quickly, and not always the same way twice. Stratum generates what has to be the same, and checks
the rest whoever wrote it:

- **`stratum check`** gives one verdict: the generated code is the one of its model, the architecture rules hold, each
  service receives the events it expects, and each requirement has its test. With `--test`, everything builds and passes.
- **`stratum rules`** keeps decisions with their reason (*"Orders must work without shipping"*). A change that breaks one isn't applied.
- **Changes** go from requirements to design, tasks and tests, as files in your repository, with a plan you review before
  anything is written.
- **`stratum mcp`** gives Claude Code, Copilot and others these same tools. What they propose goes through the same plan.

![Check: one verdict for the whole system](docs/img/check.png)

## A system you already have

```bash
stratum adopt ../my-shop                    # services, APIs, data, events, calls: with file and line
stratum adopt ../my-shop --save             # to see it in the Studio, on a map
stratum adopt copy MyShop Orders            # how that service would be in Stratum (--apply makes it)
```

It reads a .NET system that wasn't made with Stratum, without building it, running it or writing anything in it, and says what
doesn't fit (an event that arrives without a field, one nobody publishes, two services on one database), what it didn't
understand, and how much of each service it could generate. It uses no AI; for the lines it doesn't understand you can ask
one, after seeing exactly what would be sent.

`adopt copy` makes one of its services again, in your system: entities, relations, rules, CRUD and the events that match. What it
doesn't generate is left as tasks, each with its original code. `adopt compare` asks both the same (the original, only GETs) and
says what's different. It doesn't move your data or make both live together yet.

## Leaving

```bash
stratum eject --output ../shop-without-stratum --build
```

It makes a copy, and your system isn't touched. In the copy, the packages are source code in your solution, the generated
files are ordinary files, and the models and the CI steps that need the tool are gone. The smoke test ejects a system on every change.

## Good to know

- The Studio is in English and Spanish. **The messages of the CLI and the documents it writes (specification, changes, each
  service's README) are in Spanish for now**; the generated code and its comments are in English.
- It's a young project: version 1.0 is the first one meant for people who haven't talked with its author. Read the plan before
  you apply it, and keep your system in git.
- MongoDB is new in 1.1, and `stratum deploy` doesn't deploy it yet. There is no RabbitMQ or Kubernetes. What may come next is in [docs/ideas.md](docs/ideas.md) (Spanish).

## Work on Stratum

```bash
dotnet build Stratum.slnx
dotnet test Stratum.slnx
bash scripts/smoke-test.sh         # generates, builds and starts real services
powershell -ExecutionPolicy Bypass -File scripts\smoke-test.ps1    # the same on Windows
```

`src/Stratum.Core` has the model and the generators, `src/Stratum.Cli` the command, `src/Stratum.Studio` the editor (Blazor),
`templates` what is generated, and the other folders of `src` are the packages. Issues are welcome in English or Spanish.
