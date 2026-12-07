using System.Text.Json.Nodes;
using Stratum.Core.Generation;
using Stratum.Core.Model;

namespace Stratum.Core.Scenarios;

/// <summary>
/// The JSON Schema of the scenarios of a system, for the editor (completion and errors as you type): its services,
/// its events and the users of its realm, and a snippet per kind of step. Also the steps of a scenario recorded from
/// an event trace.
/// </summary>
public static class ScenarioSchema
{
    public static JsonObject Build(ScenarioSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var targets = system.Services.Select(s => s.ResourceName).Concat(system.Gateway is null ? [] : ["gateway"]).ToList();
        var topics = system.Routes.Select(r => r.Topic).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var consumers = system.Routes.SelectMany(r => r.Consumers).Distinct(StringComparer.OrdinalIgnoreCase).Select(ServiceName.ToKebab).Order(StringComparer.Ordinal).ToList();
        var routes = system.Services.SelectMany(s => s.Definition.Entities.SelectMany(e =>
        {
            var path = $"/api/v1/{EntityCodeGen.Kebab(e.Plural)}";
            return new[] { $"POST {s.ResourceName} {path}", $"GET {s.ResourceName} {path}", $"GET {s.ResourceName} {path}/{{{{id}}}}", $"PUT {s.ResourceName} {path}/{{{{id}}}}", $"DELETE {s.ResourceName} {path}/{{{{id}}}}" };
        })).ToList();

        JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);
        JsonObject Text(string description, IEnumerable<string>? values = null, bool closed = false)
        {
            var o = new JsonObject { ["type"] = "string", ["description"] = description };
            var list = values?.ToList();
            if (list is { Count: > 0 })
            {
                o[closed ? "enum" : "examples"] = Strings(list);
            }

            return o;
        }

        var duration = new JsonObject
        {
            ["description"] = "Un plazo: \"10s\", \"500ms\", \"1m\" (o segundos).",
            ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "string", ["pattern"] = @"^\d+(\.\d+)?\s*(ms|s|m|min)?$" }, new JsonObject { ["type"] = "number", ["minimum"] = 0 }),
        };
        var capture = new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Guarda valores para los pasos siguientes ({{nombre}}): { \"orderId\": \"$.id\" }.",
            ["additionalProperties"] = new JsonObject { ["type"] = "string", ["pattern"] = "^\\$" },
        };
        var services = new JsonObject { ["type"] = "array", ["items"] = Text("Un servicio que escucha el evento.", consumers, closed: true), ["uniqueItems"] = true };
        var users = system.Users.Keys.Order(StringComparer.Ordinal).ToList();

        JsonObject Step(string key, JsonObject properties, string description)
        {
            properties["description"] = new JsonObject { ["type"] = "string", ["description"] = "Para qué es este paso (opcional)." };
            return new JsonObject
            {
                ["type"] = "object",
                ["description"] = description,
                ["required"] = new JsonArray(key),
                ["properties"] = properties,
                ["additionalProperties"] = false,
            };
        }

        var request = Step("request", new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "\"MÉTODO servicio /ruta\": a un servicio (por su nombre) o al gateway.",
                ["pattern"] = $"^(GET|POST|PUT|PATCH|DELETE) ({string.Join("|", targets.Select(System.Text.RegularExpressions.Regex.Escape))}) /",
                ["examples"] = Strings(routes),
            },
            ["body"] = new JsonObject { ["description"] = "El cuerpo de la petición (JSON, con variables {{…}})." },
            ["headers"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" } },
            ["as"] = Text("Entra como este usuario del realm (Keycloak local).", users, closed: users.Count > 0),
            ["expect"] = new JsonObject { ["type"] = "integer", ["minimum"] = 100, ["maximum"] = 599, ["description"] = "El código HTTP esperado (por defecto, cualquier 2xx).", ["examples"] = new JsonArray(200, 201, 204, 400, 404) },
            ["response"] = new JsonObject { ["description"] = "Lo que tiene que traer la respuesta: solo cuentan los campos que escribas." },
            ["capture"] = capture.DeepClone(),
        }, "Una petición HTTP.");
        var publish = Step("publish", new JsonObject
        {
            ["publish"] = Text("El evento (su topic): lo publica su servicio, como un evento de prueba.", topics, closed: true),
            ["from"] = Text("Quién lo publica (lo dice el sistema).", system.Services.Select(s => s.ResourceName)),
            ["payload"] = new JsonObject { ["type"] = "object", ["description"] = "Sus datos (con variables {{…}})." },
            ["capture"] = capture.DeepClone(),
        }, "Un evento de prueba.");
        var expectEvent = Step("event", new JsonObject
        {
            ["event"] = Text("El evento que se tiene que publicar (su topic).", topics, closed: true),
            ["from"] = Text("Solo si lo publica este servicio.", system.Services.Select(s => s.ResourceName)),
            ["payload"] = new JsonObject { ["description"] = "Lo que tiene que llevar: solo cuentan los campos que escribas." },
            ["handledBy"] = services.DeepClone(),
            ["within"] = duration.DeepClone(),
            ["capture"] = capture.DeepClone(),
        }, "Espera a que se publique un evento y lo procesen sus servicios.");
        var noEvent = Step("noEvent", new JsonObject
        {
            ["noEvent"] = Text("El evento que no se tiene que publicar.", topics, closed: true),
            ["from"] = Text("Solo de este servicio.", system.Services.Select(s => s.ResourceName)),
            ["payload"] = new JsonObject { ["description"] = "Solo con estos datos." },
            ["within"] = duration.DeepClone(),
        }, "Comprueba que no se publica un evento.");
        var wait = Step("wait", new JsonObject { ["wait"] = duration.DeepClone() }, "Una pausa.");

        var snippets = new JsonArray
        {
            Snippet("request", "Petición HTTP", new JsonObject { ["request"] = routes.FirstOrDefault() ?? "POST orders /api/v1/orders", ["body"] = new JsonObject(), ["expect"] = 201, ["capture"] = new JsonObject { ["id"] = "$.id" } }),
            Snippet("event", "Esperar un evento", new JsonObject { ["event"] = topics.FirstOrDefault() ?? "orders.order-created", ["handledBy"] = new JsonArray(), ["within"] = "10s" }),
            Snippet("publish", "Evento de prueba", new JsonObject { ["publish"] = topics.FirstOrDefault() ?? "orders.order-created", ["payload"] = new JsonObject() }),
            Snippet("noEvent", "Que no se publique", new JsonObject { ["noEvent"] = topics.FirstOrDefault() ?? "orders.order-cancelled", ["within"] = "5s" }),
            Snippet("wait", "Pausa", new JsonObject { ["wait"] = "2s" }),
        };

        return new JsonObject
        {
            ["$schema"] = "http://json-schema.org/draft-07/schema#",
            ["title"] = "Escenario de Stratum",
            ["type"] = "object",
            ["required"] = new JsonArray("name", "steps"),
            ["properties"] = new JsonObject
            {
                ["$schema"] = new JsonObject { ["type"] = "string" },
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "El nombre del escenario." },
                ["description"] = new JsonObject { ["type"] = "string", ["description"] = "Qué flujo de negocio comprueba." },
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = new JsonObject { ["anyOf"] = new JsonArray(request, publish, expectEvent, noEvent, wait), ["defaultSnippets"] = snippets },
                },
            },
            ["additionalProperties"] = false,
        };

        static JsonObject Snippet(string label, string description, JsonObject body) => new() { ["label"] = label, ["description"] = description, ["body"] = body };
    }

    /// <summary>
    /// The steps of a scenario that repeats a chain of events seen in the traces: the first one published again as a
    /// test event, and each one expected, processed by the services that processed it then.
    /// </summary>
    public static JsonArray FromTrace(IReadOnlyList<EventTrace> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        var steps = new JsonArray();
        var ordered = chain.OrderBy(e => e.At).ToList();
        if (ordered.Count == 0)
        {
            return steps;
        }

        var payload = ScenarioJson.Parse(ordered[0].Payload) as JsonObject ?? [];
        payload.Remove("eventId");
        payload.Remove("occurredAt");
        steps.Add(new JsonObject
        {
            ["description"] = "Lo que empezó el flujo (si fue una petición a la API, cámbialo por un \"request\").",
            ["publish"] = ordered[0].Topic,
            ["payload"] = payload,
        });
        foreach (var e in ordered)
        {
            var handled = e.Deliveries.Where(d => d.Status == DeliveryStatus.Processed).Select(d => (JsonNode)ServiceName.ToKebab(d.Service)).ToList();
            var step = new JsonObject { ["event"] = e.Topic };
            if (handled.Count > 0)
            {
                step["handledBy"] = new JsonArray([.. handled]);
            }

            step["within"] = "10s";
            steps.Add(step);
        }

        return steps;
    }
}
