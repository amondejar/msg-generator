using System.Text.RegularExpressions;
using Stratum.Core;
using Stratum.Core.Model;
using static Stratum.Studio.Localization.I18n;

namespace Stratum.Studio.State;

/// <summary>
/// What the entity dialogs edit: a copy of a property, operation, enumeration or item type. Nothing reaches the draft
/// until "Guardar y cerrar" (<c>ApplyTo</c>); "Cerrar" just drops the copy.
/// </summary>
public static partial class EntityEditors
{
    /// <summary>Basic types offered in the type selectors.</summary>
    public static readonly string[] BasicTypes = ["string", "int", "long", "decimal", "bool", "guid", "date", "datetime"];

    public const string One = "one";
    public const string Optional = "optional";
    public const string List = "list";

    /// <summary>Names the generated code already uses on every entity.</summary>
    private static readonly string[] Reserved = ["Id", "CreatedAt", "UpdatedAt"];

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*$")]
    private static partial Regex Identifier();

    /// <summary>Null if the name is a valid C# identifier for Stratum (letters and digits); else why not.</summary>
    public static string? CheckName(string? name, string what)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? L($"Ponle nombre {what}.", $"Give {what} a name.")
            : !Identifier().IsMatch(trimmed) ? L($"«{trimmed}» no vale como nombre {what}: solo letras y números, empezando por letra (p. ej. UnitPrice).", $"'{trimmed}' isn't valid as the name of {what}: only letters and digits, starting with a letter (e.g. UnitPrice).")
            : null;
    }

    internal static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The validation of a property as it's typed: of an entity, or of a field of a value object or an item type.</summary>
    public abstract class RuleInputs
    {
        // Validation, as typed in the dialog (numbers as text: empty = no rule).
        public string MinLength { get; set; } = string.Empty;

        public string MaxLength { get; set; } = string.Empty;

        public string Format { get; set; } = string.Empty;

        public string Pattern { get; set; } = string.Empty;

        public string Example { get; set; } = string.Empty;

        public string Min { get; set; } = string.Empty;

        public string Max { get; set; } = string.Empty;

        /// <summary>No other row can have the same value (only an entity's own property).</summary>
        public bool Unique { get; set; }

        // What the row it points to (a copy of another service's entity) has to be like. One condition in fields; several, as text.
        public string RequiresProperty { get; set; } = string.Empty;

        public string RequiresOperator { get; set; } = "=";

        public string RequiresValue { get; set; } = string.Empty;

        /// <summary>Set when there are several conditions ("Status = Active and Level >= 3"): they're edited as they're written.</summary>
        public string? RequiresText { get; set; }

        public string RequiresMessage { get; set; } = string.Empty;

        /// <summary>It points to a copy of another service's entity (one, not a list).</summary>
        public virtual bool HasRequires => false;

        protected abstract string RuleType { get; }

        protected abstract bool IsListOfValues { get; }

        /// <summary>A text (length, format, pattern) and not a list.</summary>
        public bool HasTextRules => RuleType == "string" && !IsListOfValues;

        /// <summary>A number (range) and not a list.</summary>
        public bool HasNumberRules => RuleType is "int" or "long" or "decimal" && !IsListOfValues;

        /// <summary>The rules typed in the dialog, or an error when a number can't be read.</summary>
        public (PropertyRules? Rules, string? Error) ReadRules()
        {
            static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            int? length = null, maxLength = null;
            decimal? min = null, max = null;
            if (Clean(MinLength) is { } a && !int.TryParse(a, System.Globalization.CultureInfo.InvariantCulture, out var la))
            {
                return (null, L("La longitud mínima debe ser un número entero.", "The minimum length must be a whole number."));
            }

            if (Clean(MaxLength) is { } b && !int.TryParse(b, System.Globalization.CultureInfo.InvariantCulture, out var lb))
            {
                return (null, L("La longitud máxima debe ser un número entero.", "The maximum length must be a whole number."));
            }

            if (Clean(Min) is { } c && !decimal.TryParse(c, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var mc))
            {
                return (null, L("El mínimo debe ser un número (con punto decimal).", "The minimum must be a number (with a decimal point)."));
            }

            if (Clean(Max) is { } d && !decimal.TryParse(d, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var md))
            {
                return (null, L("El máximo debe ser un número (con punto decimal).", "The maximum must be a number (with a decimal point)."));
            }

            if (Clean(MinLength) is { } x)
            {
                length = int.Parse(x, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (Clean(MaxLength) is { } y)
            {
                maxLength = int.Parse(y, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (Clean(Min) is { } z)
            {
                min = decimal.Parse(z, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (Clean(Max) is { } w)
            {
                max = decimal.Parse(w, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);
            }

            var rules = new PropertyRules
            {
                MinLength = length is > 0 ? length : null,
                MaxLength = maxLength,
                Format = Clean(Format),
                Pattern = Clean(Pattern),
                Example = Clean(Example),
                Min = min,
                Max = max,
                Unique = Unique ? true : null,
            };
            if (!HasRequires)
            {
                return (PropertyDraft.Fitting(rules, RuleType, IsListOfValues), null);
            }

            if (RequiresText is null && Clean(RequiresProperty) is null)
            {
                return (null, null);
            }

            if (RequiresText is null && Clean(RequiresValue) is null)
            {
                return (null, L($"Falta el valor que tiene que tener {RequiresProperty}.", $"The value {RequiresProperty} has to have is missing."));
            }

            var requires = RequiresText is { } text ? Clean(text) : $"{RequiresProperty.Trim()} {RequiresOperator} {RequiresValue.Trim()}";
            try
            {
                return (requires is null ? null : new PropertyRules { Requires = ReferenceRequirement.Normalize(requires), RequiresMessage = Clean(RequiresMessage) }, null);
            }
            catch (StratumException ex)
            {
                return (null, ex.Message);
            }
        }

        protected void Fill(PropertyRules? rules)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            MinLength = rules?.MinLength?.ToString(culture) ?? string.Empty;
            MaxLength = rules?.MaxLength?.ToString(culture) ?? string.Empty;
            Format = rules?.Format ?? string.Empty;
            Pattern = rules?.Pattern ?? string.Empty;
            Example = rules?.Example ?? string.Empty;
            Min = rules?.Min is { } min ? ValueRules.Number(min) : string.Empty;
            Max = rules?.Max is { } max ? ValueRules.Number(max) : string.Empty;
            Unique = rules?.Unique == true;
            RequiresMessage = rules?.RequiresMessage ?? string.Empty;
            if (rules?.Requires is { } requires)
            {
                try
                {
                    var conditions = ReferenceRequirement.Parse(requires);
                    (RequiresProperty, RequiresOperator, RequiresValue) = (conditions[0].Property, conditions[0].Operator, string.Join('|', conditions[0].Values));
                    RequiresText = conditions.Count > 1 ? requires : null;
                }
                catch (StratumException)
                {
                    RequiresText = requires;   // written by hand: as it is
                }
            }
        }
    }

    /// <summary>A row of a list of fields: parameters of an operation, properties of an item type.</summary>
    public sealed class FieldRow : RuleInputs
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>A basic type, an enumeration or an item type, by name.</summary>
        public string Type { get; set; } = "string";

        /// <summary><see cref="One"/>, <see cref="Optional"/> or <see cref="List"/>.</summary>
        public string Kind { get; set; } = One;

        public bool IsBlank => string.IsNullOrWhiteSpace(Name);

        /// <summary>Its rules are open in the dialog.</summary>
        public bool ShowRules { get; set; }

        /// <summary>The type it had when it asked something of its row: the rule stays while the type does.</summary>
        private string? asked;

        public override bool HasRequires => asked is not null && asked == Type && Kind != List;

        protected override string RuleType => Type;

        protected override bool IsListOfValues => Kind == List;

        /// <summary>The same row with the rules it had in stratum.json.</summary>
        public FieldRow With(PropertyRules? rules)
        {
            asked = rules?.Requires is null ? null : Type;
            Fill(rules);
            return this;
        }
    }

    /// <summary>"Reason:string, Codes:string[], Note:string?" → rows (tolerant: what can't be read stays as typed).</summary>
    public static List<FieldRow> ParseRows(string? spec)
    {
        var rows = new List<FieldRow>();
        foreach (var part in (spec ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? part : part[..colon].Trim();
            var type = colon < 0 ? "string" : part[(colon + 1)..].Trim();
            var kind = One;
            if (type.EndsWith('?'))
            {
                kind = Optional;
                type = type[..^1].TrimEnd();
            }

            if (type.EndsWith("[]", StringComparison.Ordinal))
            {
                kind = List;
                type = type[..^2].TrimEnd();
            }

            rows.Add(new FieldRow { Name = name, Type = type.Length == 0 ? "string" : type, Kind = kind });
        }

        return rows;
    }

    /// <summary>Rows → "Name:type, Codes:string[], Note:string?" (blank rows are skipped).</summary>
    public static string ComposeRows(IEnumerable<FieldRow> rows) =>
        string.Join(", ", rows.Where(r => !r.IsBlank).Select(r =>
            $"{r.Name.Trim()}:{r.Type.Trim()}{(r.Kind == List ? "[]" : string.Empty)}{(r.Kind == Optional ? "?" : string.Empty)}"));

    private static string? CheckRows(IReadOnlyList<FieldRow> rows, string what)
    {
        foreach (var row in rows.Where(r => !r.IsBlank))
        {
            if (CheckName(row.Name, what) is { } error)
            {
                return error;
            }
        }

        var duplicate = rows.Where(r => !r.IsBlank).GroupBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        return duplicate is null ? null : L($"«{duplicate.Key}» está repetido.", $"'{duplicate.Key}' is repeated.");
    }

    /// <summary>A property of an entity.</summary>
    public sealed class PropertyEditor : RuleInputs
    {
        /// <summary>The property being edited; null for a new one.</summary>
        public PropertyDraft? Original { get; init; }

        public string Name { get; set; } = string.Empty;

        /// <summary>Same encoding as <see cref="PropertyDraft.Type"/>: "string", "#Enum", "*ItemType", "@Entity".</summary>
        public string Type { get; set; } = "string";

        public string Kind { get; set; } = One;

        /// <summary>For a reference: 1–1 instead of 1–N.</summary>
        public bool OneToOne { get; set; }

        /// <summary>For a reference: restrict, cascade or setNull.</summary>
        public string OnDelete { get; set; } = DeleteBehaviors.Restrict;

        public bool IsItem => Type.StartsWith(PropertyDraft.ItemPrefix, StringComparison.Ordinal);

        public bool IsReference => Type.StartsWith(PropertyDraft.ReferencePrefix, StringComparison.Ordinal);

        public bool CanBeUnique => Type is "string" or "int" or "long" && EffectiveKind != List;

        /// <summary>What Kind really is (a reference as a list is an N–M relation).</summary>
        public string EffectiveKind => Kind;

        public override bool HasRequires => Type.StartsWith(PropertyDraft.ReplicaPrefix, StringComparison.Ordinal) && EffectiveKind != List;

        protected override string RuleType => Type;

        protected override bool IsListOfValues => EffectiveKind == List;

        /// <summary>An N–M relation: a list of ids of another entity.</summary>
        public bool IsMany => IsReference && Kind == List;

        public static PropertyEditor New(EntityDraft entity) =>
            new() { Name = string.Empty, Type = "string", Kind = One };

        public static PropertyEditor For(PropertyDraft property)
        {
            var editor = new PropertyEditor
            {
                Original = property,
                Name = property.Name,
                Type = property.Type,
                Kind = property.IsList ? List : property.Nullable ? Optional : One,
                OneToOne = property.OneToOne,
                OnDelete = property.OnDelete,
            };
            editor.Fill(property.Rules);
            return editor;
        }

        public string? Validate(EntityDraft entity)
        {
            if (CheckName(Name, L("a la propiedad", "the property")) is { } error)
            {
                return error;
            }

            if (Reserved.Any(r => Same(r, Name)))
            {
                return L($"{Name.Trim()} ya lo genera Stratum en todas las entidades.", $"Stratum already generates {Name.Trim()} in every entity.");
            }

            if (entity.Properties.Any(p => p != Original && Same(p.Name, Name)))
            {
                return L($"{entity.Name} ya tiene una propiedad {Name.Trim()}.", $"{entity.Name} already has a property {Name.Trim()}.");
            }

            if (IsMany && OnDelete == DeleteBehaviors.SetNull)
            {
                return L("En una relación N–M, al borrar se impide o se quita de la lista.", "In an N–M relation, deleting is prevented or it leaves the list.");
            }

            if (IsReference && !IsMany && OnDelete == DeleteBehaviors.SetNull && EffectiveKind != Optional)
            {
                return L("«Vaciar» solo vale para una relación opcional: márcala como opcional o elige otra opción al borrar.", "«Set empty» only works for an optional relation: make it optional or choose another delete option.");
            }

            if (IsReference && !IsMany && TypeName(Type) == entity.Name && OnDelete != DeleteBehaviors.Restrict)
            {
                return L("Una relación con la propia entidad solo puede impedir el borrado (SQL Server rechaza los ciclos en cascada).", "A relation to the same entity can only prevent the delete (SQL Server rejects cascade cycles).");
            }

            var (rules, rulesError) = ReadRules();
            if (rulesError is not null)
            {
                return rulesError;
            }

            if (rules is not null && ValueRules.Problems(new PropertyDefinition { Name = Name.Trim(), Type = HasRequires ? "guid" : Type, ReplicaOf = HasRequires ? TypeName(Type) : null, Nullable = EffectiveKind == Optional, Rules = rules }, entity.Name).FirstOrDefault() is { } problem)
            {
                return problem[(problem.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
            }

            return null;
        }

        /// <summary>The draft this editor turns into (the same object when editing: renames keep their original name).</summary>
        public PropertyDraft ApplyTo(EntityDraft entity)
        {
            var target = Original ?? new PropertyDraft();
            target.Name = Name.Trim();
            target.Type = Type;
            target.List = EffectiveKind == List;
            target.Nullable = EffectiveKind == Optional;
            target.OneToOne = IsReference && !IsMany && OneToOne;
            target.OnDelete = IsReference ? OnDelete : DeleteBehaviors.Restrict;
            target.Rules = ReadRules().Rules;
            if (Original is null)
            {
                entity.Properties.Add(target);
            }

            return target;
        }

        /// <summary>A preview of the property as it would be written with --props.</summary>
        public string Spec => $"{(Name.Trim().Length == 0 ? "?" : Name.Trim())}:{TypeName(Type)}{(EffectiveKind == List ? "[]" : string.Empty)}{(EffectiveKind == Optional ? "?" : string.Empty)}";
    }

    /// <summary>What Stratum generates for a property (shown next to it).</summary>
    public static string Generates(PropertyDraft p) => p.ReplicaOf is { } replica
        ? L($"Id de {replica} (réplica de otro servicio) · se comprueba al guardar que está en la réplica · sin clave ajena", $"Id of {replica} (another service's replica) · checked to be in the replica when saved · no foreign key")
            + (p.Rules?.Requires is { } requires ? L($" · solo con {requires}", $" · only with {requires}") : string.Empty)
            + (p.Nullable ? L(" · opcional", " · optional") : string.Empty)
        : p.Item is { } item
        ? p.IsList
            ? L($"Tabla propia de {item} · se reemplaza entera", $"Own table of {item} · replaced as a whole")
            : L($"Columnas de {item} en esta tabla", $"Columns of {item} in this table") + (p.Nullable ? L(" · opcional", " · optional") : string.Empty)
        : p.References is { } linked && p.IsList
        ? L($"N–M · lista de ids de {linked} (comprueba que existen) · ", $"N–M · list of {linked} ids (checked to exist) · ")
            + (p.OnDelete == DeleteBehaviors.Cascade ? L($"al borrar un {linked} se quita de la lista", $"deleting a {linked} takes it out of the list") : L($"impide borrar un {linked} en uso", $"prevents deleting a {linked} in use"))
        : p.IsList
        ? (p.Enum is not null ? L("Lista de textos", "List of texts") : L("Columna JSON · vacía por defecto", "JSON column · empty by default"))
        : p.References is { } target
        ? (p.OneToOne ? "1–1 · " : "1–N · ") + L($"clave ajena a {target}", $"foreign key to {target}") + (p.Nullable ? L(" · opcional", " · optional") : string.Empty)
            + p.OnDelete switch
            {
                DeleteBehaviors.Cascade => L(" · se borra con él", " · deleted with it"),
                DeleteBehaviors.SetNull => L(" · se vacía al borrarlo", " · emptied when it's deleted"),
                _ => L(" · impide borrarlo", " · prevents deleting it"),
            }
        : p.Enum is { } en
        ? L("Texto en la BD · valor desconocido → 400", "Text in the DB · unknown value → 400") + (p.Nullable ? L(" · opcional", " · optional") : string.Empty)
        : (p.Type, p.Nullable) switch
    {
        ("string", false) => $"Required · {TextRules(p)}",
        ("string", true) => TextRules(p) + L(" · columna nullable", " · nullable column"),
        ("decimal", _) => L("Precisión (18, 2)", "Precision (18, 2)") + Range(p) + (p.Nullable ? " · nullable" : string.Empty),
        (_, true) => L("Columna nullable", "Nullable column") + Range(p),
        _ => L("Columna obligatoria", "Required column") + Range(p),
    };

    private static string TextRules(PropertyDraft p)
    {
        var r = p.Rules;
        var parts = new List<string> { r?.MinLength is { } min ? $"Length({min}–{r.MaxLength ?? PropertyTypes.DefaultStringLength})" : $"MaxLength({r?.MaxLength ?? PropertyTypes.DefaultStringLength})" };
        if (r?.Format is { } format)
        {
            parts.Add(format switch { TextFormats.Email => "Email", TextFormats.Url => "Url", _ => L("Teléfono", "Phone") });
        }

        if (r?.Pattern is { } pattern)
        {
            parts.Add(L($"patrón {pattern}", $"pattern {pattern}"));
        }

        if (r?.Unique == true)
        {
            parts.Add(L("único", "unique"));
        }

        return string.Join(" · ", parts);
    }

    private static string Range(PropertyDraft p) => p.Rules is { Min: not null } or { Max: not null }
        ? $" · Range({(p.Rules.Min is { } a ? ValueRules.Number(a) : "…")}..{(p.Rules.Max is { } b ? ValueRules.Number(b) : "…")})"
        : string.Empty;

    /// <summary>"#OrderStatus" → "OrderStatus"; "string" → "string".</summary>
    public static string TypeName(string type) =>
        type.Length > 0 && (type[0] == PropertyDraft.EnumPrefix[0] || type[0] == PropertyDraft.ItemPrefix[0] || type[0] == PropertyDraft.ReferencePrefix[0]
                            || type[0] == PropertyDraft.ReplicaPrefix[0]) ? type[1..] : type;

    /// <summary>A business operation of an aggregate (clean-ddd).</summary>
    public sealed class OperationEditor
    {
        public OperationDraft? Original { get; init; }

        public string Name { get; set; } = string.Empty;

        public string Event { get; set; } = string.Empty;

        public bool Publish { get; set; }

        public List<FieldRow> Parameters { get; init; } = [];

        public static OperationEditor For(OperationDraft operation) => new()
        {
            Original = operation,
            Name = operation.Name,
            Event = operation.Event,
            Publish = operation.Publish,
            Parameters = ParseRows(operation.Parameters),
        };

        public string ParameterSpec => ComposeRows(Parameters);

        public string? Validate(EntityDraft entity, IReadOnlyCollection<string> enums, IReadOnlyCollection<string> types)
        {
            if (CheckName(Name, L("a la operación", "the operation")) is { } error)
            {
                return error;
            }

            if (entity.Operations.Any(o => o != Original && Same(o.Name, Name)))
            {
                return L($"{entity.Name} ya tiene una operación {Name.Trim()}.", $"{entity.Name} already has an operation {Name.Trim()}.");
            }

            if (!string.IsNullOrWhiteSpace(Event) && CheckName(Event, L("al evento", "the event")) is { } eventError)
            {
                return eventError;
            }

            if (Publish && !string.IsNullOrWhiteSpace(Event) && !Event.Trim().StartsWith(entity.Name, StringComparison.Ordinal))
            {
                return L($"Para publicarlo, el evento tiene que empezar por {entity.Name} (p. ej. {entity.Name}{Event.Trim()}).", $"To publish it, the event has to start with {entity.Name} (e.g. {entity.Name}{Event.Trim()}).");
            }

            if (CheckRows(Parameters, L("al parámetro", "the parameter")) is { } rowError)
            {
                return rowError;
            }

            try
            {
                if (ParameterSpec.Length > 0)
                {
                    PropertyTypes.Parse(ParameterSpec, enums, types, singleItems: true);
                }
            }
            catch (StratumException e)
            {
                return e.Message;
            }

            return null;
        }

        public OperationDraft ApplyTo(EntityDraft entity)
        {
            var target = Original ?? new OperationDraft();
            target.Name = Name.Trim();
            target.Event = Event.Trim();
            target.Publish = Publish;
            target.Parameters = ParameterSpec;
            if (Original is null)
            {
                entity.Operations.Add(target);
            }

            return target;
        }
    }

    /// <summary>An enumeration of the service.</summary>
    public sealed class EnumEditor
    {
        public EnumDraft? Original { get; init; }

        public string Name { get; set; } = string.Empty;

        public List<string> Values { get; init; } = [];

        public static EnumEditor New() => new() { Values = ["", ""] };

        public static EnumEditor For(EnumDraft draft) => new()
        {
            Original = draft,
            Name = draft.Name,
            Values = [.. draft.Values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
        };

        public IEnumerable<string> FilledValues => Values.Select(v => v.Trim()).Where(v => v.Length > 0);

        public string? Validate(ServiceDraft draft)
        {
            if (CheckName(Name, L("al enumerado", "the enumeration")) is { } error)
            {
                return error;
            }

            if (draft.Enums.Any(e => e != Original && Same(e.Name, Name)) || draft.Types.Any(t => Same(t.Name, Name)) || draft.Entities.Any(e => Same(e.Name, Name)))
            {
                return L($"Ya hay algo que se llama {Name.Trim()} en el servicio.", $"There already is something called {Name.Trim()} in the service.");
            }

            if (!FilledValues.Any())
            {
                return L("Añade al menos un valor.", "Add at least one value.");
            }

            foreach (var value in FilledValues)
            {
                if (CheckName(value, L("a un valor", "a value")) is { } valueError)
                {
                    return valueError;
                }
            }

            var duplicate = FilledValues.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            return duplicate is null ? null : L($"El valor {duplicate.Key} está repetido.", $"The value {duplicate.Key} is repeated.");
        }

        /// <summary>Values that were saved before and are gone now (rows in the database may still hold them).</summary>
        public IReadOnlyList<string> RemovedValues =>
            Original is null ? [] : [.. Original.Values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(v => !FilledValues.Contains(v, StringComparer.Ordinal))];

        public EnumDraft ApplyTo(ServiceDraft draft)
        {
            var target = Original ?? new EnumDraft();
            target.Name = Name.Trim();
            target.Values = string.Join(", ", FilledValues);
            if (Original is null)
            {
                draft.Enums.Add(target);
            }

            return target;
        }
    }

    /// <summary>An item type (the elements of a list of objects).</summary>
    public sealed class TypeEditor
    {
        public TypeDraft? Original { get; init; }

        public string Name { get; set; } = string.Empty;

        public List<FieldRow> Properties { get; init; } = [];

        /// <summary>A value object (Money, Email) rather than an item type for lists (OrderLine).</summary>
        public bool ValueObject { get; init; }

        public static TypeEditor New(bool valueObject = false) => new() { Properties = [new FieldRow()], ValueObject = valueObject };

        public static TypeEditor For(TypeDraft draft) => new() { Original = draft, Name = draft.Name, Properties = [.. ParseRows(draft.Properties).Select(r => r.With(draft.Rules.GetValueOrDefault(r.Name)))], ValueObject = draft.ValueObject };

        public string Spec => ComposeRows(Properties);

        public string? Validate(ServiceDraft draft, IReadOnlyCollection<string> enums)
        {
            if (CheckName(Name, ValueObject ? L("al value object", "the value object") : L("al tipo", "the type")) is { } error)
            {
                return error;
            }

            if (draft.Types.Any(t => t != Original && Same(t.Name, Name)) || draft.Enums.Any(e => Same(e.Name, Name)) || draft.Entities.Any(e => Same(e.Name, Name)))
            {
                return L($"Ya hay algo que se llama {Name.Trim()} en el servicio.", $"There already is something called {Name.Trim()} in the service.");
            }

            if (Properties.All(r => r.IsBlank))
            {
                return L("Añade al menos una propiedad.", "Add at least one property.");
            }

            if (CheckRows(Properties, L("a la propiedad", "the property")) is { } rowError)
            {
                return rowError;
            }

            try
            {
                // An item can hold the service's value objects (OrderLine.UnitPrice:Money); a value object can't.
                var valueObjects = ValueObject ? [] : draft.ValueObjectNames.Where(n => Original is null || n != Original.Name.Trim()).ToList();
                var fields = PropertyTypes.Parse(Spec, enums, valueObjects);
                if (fields.FirstOrDefault(f => f.References is not null) is { } unknown)
                {
                    return ValueObject
                        ? L($"{unknown.References}: un value object solo tiene campos de tipos básicos y enumerados.", $"{unknown.References}: a value object only has fields of basic types and enumerations.")
                        : L($"{unknown.References} no es un tipo básico, un enumerado ni un value object del servicio.", $"{unknown.References} isn't a basic type, an enumeration or a value object of the service.");
                }

                foreach (var row in Properties.Where(r => !r.IsBlank))
                {
                    var (rules, wrong) = row.ReadRules();
                    if (wrong is not null)
                    {
                        return $"{row.Name.Trim()}: {wrong}";
                    }

                    if (rules is not null && fields.FirstOrDefault(f => Same(f.Name, row.Name)) is { } field
                        && ValueRules.Problems(field with { Rules = rules }, Name.Trim()).FirstOrDefault() is { } problem)
                    {
                        return $"{row.Name.Trim()}: {problem[(problem.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim()}";
                    }
                }

                if (ValueObject && fields is [{ } single] && (single.Nullable || single.Type == PropertyTypes.EnumType))
                {
                    return L("Un value object de un solo campo es ese valor: su campo es obligatorio y de un tipo básico (p. ej. Value: string).",
                             "A value object of one field is that value: its field is required and of a basic type (e.g. Value: string).");
                }
            }
            catch (StratumException e)
            {
                return e.Message;
            }

            return null;
        }

        public TypeDraft ApplyTo(ServiceDraft draft)
        {
            var target = Original ?? new TypeDraft { ValueObject = ValueObject };
            target.Name = Name.Trim();
            target.Properties = Spec;
            target.Rules = Properties.Where(r => !r.IsBlank).Select(r => (Name: r.Name.Trim(), r.ReadRules().Rules)).Where(r => r.Rules is not null)
                .DistinctBy(r => r.Name).ToDictionary(r => r.Name, r => r.Rules!, StringComparer.Ordinal);
            if (Original is null)
            {
                draft.Types.Add(target);
            }

            return target;
        }
    }
}
