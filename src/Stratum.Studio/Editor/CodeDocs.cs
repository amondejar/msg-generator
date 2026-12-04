using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Stratum.Studio.Editor;

/// <summary>
/// The XML documentation of a referenced assembly (the .xml next to the .dll, as the .NET packs and NuGet packages ship
/// it): what the editor shows for .NET's and the packages' types and members. Read the first time it's needed.
/// </summary>
internal sealed class XmlDocs : DocumentationProvider
{
    private static readonly ConcurrentDictionary<string, XmlDocs> ByPath = new(StringComparer.Ordinal);

    private readonly string path;
    private readonly Lazy<Dictionary<string, string>> members;

    private XmlDocs(string path)
    {
        this.path = path;
        members = new Lazy<Dictionary<string, string>>(Read, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The documentation of <paramref name="assembly"/>, when it has an .xml next to it.</summary>
    public static XmlDocs? For(string assembly)
    {
        var xml = Path.ChangeExtension(assembly, ".xml");
        return File.Exists(xml) ? ByPath.GetOrAdd(xml, p => new XmlDocs(p)) : null;
    }

    protected override string? GetDocumentationForSymbol(string documentationMemberID, CultureInfo preferredCulture, CancellationToken cancellationToken = default) =>
        members.Value.GetValueOrDefault(documentationMemberID);

    public override bool Equals(object? obj) => obj is XmlDocs other && other.path == path;

    public override int GetHashCode() => path.GetHashCode(StringComparison.Ordinal);

    private Dictionary<string, string> Read()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = false });
            while (reader.ReadToFollowing("member"))
            {
                if (reader.GetAttribute("name") is { Length: > 0 } name)
                {
                    result[name] = reader.ReadOuterXml();
                }
            }
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
        {
            // Without documentation: only the signatures.
        }

        return result;
    }
}

/// <summary>A documentation comment (&lt;summary&gt;, &lt;param&gt;, &lt;returns&gt;…) as the editor's Markdown.</summary>
internal static class CodeDocs
{
    /// <summary>The comment of <paramref name="symbol"/> (following &lt;inheritdoc/&gt; to what it overrides or implements).</summary>
    public static XElement? Comment(ISymbol symbol)
    {
        var start = symbol is IMethodSymbol { ReducedFrom: { } extension } ? extension : symbol;   // x.Method() of an extension
        for (var (current, depth) = (start.OriginalDefinition, 0); current is not null && depth < 5; depth++)
        {
            var xml = current.GetDocumentationCommentXml(CultureInfo.InvariantCulture, expandIncludes: false);
            if (string.IsNullOrWhiteSpace(xml))
            {
                xml = null;
            }

            XElement? element = null;
            if (xml is not null)
            {
                try
                {
                    element = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
                }
                catch (XmlException)
                {
                    return null;
                }
            }

            if (element is not null && element.Element("inheritdoc") is null)
            {
                return element;
            }

            current = Inherited(current);
        }

        return null;
    }

    /// <summary>The summary as Markdown (empty when there's none).</summary>
    public static string Summary(ISymbol symbol) => Comment(symbol) is { } comment ? Section(comment.Element("summary")) : string.Empty;

    /// <summary>Summary, returns and remarks, for a hover or a suggestion.</summary>
    public static string Describe(ISymbol symbol, bool english)
    {
        if (Comment(symbol) is not { } comment)
        {
            return string.Empty;
        }

        var text = new StringBuilder(Section(comment.Element("summary")));
        if (Section(comment.Element("returns")) is { Length: > 0 } returns)
        {
            text.Append("\n\n").Append(english ? "**Returns:** " : "**Devuelve:** ").Append(returns);
        }

        var exceptions = comment.Elements("exception")
            .Select(e => Short((string?)e.Attribute("cref") ?? string.Empty))
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (exceptions.Count > 0)
        {
            text.Append("\n\n").Append(english ? "**Exceptions:** " : "**Excepciones:** ").Append(string.Join(", ", exceptions.Select(e => $"`{e}`")));
        }

        return text.ToString().Trim();
    }

    /// <summary>The &lt;param name="…"&gt; of a parameter (or &lt;typeparam&gt;).</summary>
    public static string Parameter(ISymbol owner, string name)
    {
        if (Comment(owner) is not { } comment)
        {
            return string.Empty;
        }

        var element = comment.Elements("param").Concat(comment.Elements("typeparam"))
            .FirstOrDefault(p => (string?)p.Attribute("name") == name);
        return Section(element);
    }

    /// <summary>One section of the comment as Markdown: references as `Name`, paragraphs, code.</summary>
    public static string Section(XElement? element)
    {
        if (element is null)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        Append(element, text);
        return Tidy(text.ToString());
    }

    private static void Append(XElement element, StringBuilder text)
    {
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText value:
                    text.Append(value.Value);
                    break;
                case XElement child:
                    switch (child.Name.LocalName)
                    {
                        case "see" or "seealso":
                            var reference = (string?)child.Attribute("langword") ?? Short((string?)child.Attribute("cref") ?? (string?)child.Attribute("href") ?? string.Empty);
                            text.Append(child.Value is { Length: > 0 } label ? label : $"`{reference}`");
                            break;
                        case "paramref" or "typeparamref":
                            text.Append('`').Append((string?)child.Attribute("name")).Append('`');
                            break;
                        case "c":
                            text.Append('`').Append(child.Value).Append('`');
                            break;
                        case "code":
                            text.Append("\n\n```csharp\n").Append(child.Value.Trim('\n', '\r')).Append("\n```\n\n");
                            break;
                        case "para" or "br":
                            text.Append("\n\n");
                            Append(child, text);
                            text.Append("\n\n");
                            break;
                        case "list":
                            foreach (var item in child.Elements("item"))
                            {
                                text.Append("\n\n- ");
                                Append(item.Element("description") ?? item, text);
                            }

                            text.Append("\n\n");
                            break;
                        default:
                            Append(child, text);
                            break;
                    }

                    break;
            }
        }
    }

    /// <summary>"T:System.Collections.Generic.List`1" → "List&lt;T&gt;"; "M:System.String.Join(…)" → "String.Join".</summary>
    internal static string Short(string cref)
    {
        var kind = cref.Length > 2 && cref[1] == ':' ? cref[0] : 'T';
        if (cref.Length > 2 && cref[1] == ':')
        {
            cref = cref[2..];
        }

        var parameters = cref.IndexOf('(', StringComparison.Ordinal);
        if (parameters >= 0)
        {
            cref = cref[..parameters];
        }

        var parts = cref.Split('.');
        if (kind is 'M' or 'P' or 'F' or 'E' && parts.Length >= 2)
        {
            return parts[^1] == "#ctor" ? Generic(parts[^2]) : $"{Generic(parts[^2])}.{Generic(parts[^1])}";
        }

        return Generic(parts[^1]);

        static string Generic(string part)
        {
            var tick = part.IndexOf('`', StringComparison.Ordinal);
            return tick < 0 ? part : part[..tick] + (part.Length > tick + 1 && part[tick + 1] == '`' ? string.Empty : "<T>");
        }
    }

    /// <summary>Spaces and line breaks of the XML collapsed; paragraphs and code blocks kept.</summary>
    private static string Tidy(string text)
    {
        var result = new StringBuilder();
        var blocks = text.Split("```", StringSplitOptions.None);
        for (var i = 0; i < blocks.Length; i++)
        {
            if (i % 2 == 1)
            {
                result.Append("```").Append(blocks[i]).Append("```");
                continue;
            }

            var paragraphs = blocks[i].Replace("\r", string.Empty, StringComparison.Ordinal)
                .Split("\n\n", StringSplitOptions.None)
                .Select(p => string.Join(' ', p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Select(p => p.Trim())
                .Where(p => p.Length > 0);
            result.Append(string.Join("\n\n", paragraphs));
            if (i < blocks.Length - 1)
            {
                result.Append("\n\n");
            }
        }

        return result.ToString().Trim();
    }

    /// <summary>What an &lt;inheritdoc/&gt; points to: the member overridden, or the interface member implemented.</summary>
    private static ISymbol? Inherited(ISymbol symbol)
    {
        switch (symbol)
        {
            case IMethodSymbol { OverriddenMethod: { } overridden }:
                return overridden;
            case IPropertySymbol { OverriddenProperty: { } overridden }:
                return overridden;
            case IEventSymbol { OverriddenEvent: { } overridden }:
                return overridden;
            case INamedTypeSymbol type:
                return type.BaseType is { SpecialType: not SpecialType.System_Object } baseType ? baseType : type.Interfaces.FirstOrDefault();
        }

        if (symbol.ContainingType is { } containing)
        {
            foreach (var contract in containing.AllInterfaces)
            {
                foreach (var member in contract.GetMembers(symbol.Name))
                {
                    if (SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(member), symbol))
                    {
                        return member;
                    }
                }
            }
        }

        return null;
    }
}
