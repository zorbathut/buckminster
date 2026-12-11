// Reads a compiler-emitted XML doc file into id -> first summary line, and validates every documented ID against the reflection-built set, so no doc line goes silently missing.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Buckminster.ApiDump;

internal sealed class DocXml
{
    private readonly Dictionary<string, string> summaries;
    private readonly List<string> documentedIds;

    private DocXml(Dictionary<string, string> summaries, List<string> documentedIds)
    {
        this.summaries = summaries;
        this.documentedIds = documentedIds;
    }

    /// <summary>An empty doc set, for tests that pin signature rendering without an XML file.</summary>
    public static DocXml Empty()
    {
        return new DocXml(new Dictionary<string, string>(StringComparer.Ordinal), new List<string>());
    }

    public static DocXml Load(string path)
    {
        return Parse(XDocument.Load(path), path);
    }

    /// <summary>Builds a DocXml from an already-parsed document; source names it in errors.</summary>
    public static DocXml Parse(XDocument document, string source)
    {
        Dictionary<string, string> summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> documentedIds = new List<string>();
        foreach (XElement member in document.Descendants("member"))
        {
            string? id = member.Attribute("name")?.Value;
            if (id == null)
            {
                continue;
            }
            documentedIds.Add(id);
            // Bare `///` text with no <summary> compiles fine but carries no doc line, so it would vanish from the dump silently. Docs made only of other tags (<inheritdoc/>, <param>) carry no summary by design and pass.
            if (member.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
            {
                throw new ApiDumpException($"{source}: {id} has doc text outside any tag; wrap it in <summary>...</summary>");
            }
            XElement? summary = member.Element("summary");
            if (summary == null)
            {
                continue;
            }
            string? firstLine = Flatten(summary).Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
            if (firstLine == null)
            {
                throw new ApiDumpException($"{source}: {id} has an empty <summary>; write one or delete it");
            }
            summaries[id] = firstLine;
        }
        return new DocXml(summaries, documentedIds);
    }

    public string? SummaryFor(string? id)
    {
        if (id == null)
        {
            return null;
        }
        return summaries.TryGetValue(id, out string? line) ? line : null;
    }

    public void ValidateAgainst(HashSet<string> knownIds, string assemblyName)
    {
        List<string> unknown = documentedIds.Where(id => !knownIds.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            string sample = string.Join(", ", unknown.Take(10));
            throw new ApiDumpException($"{assemblyName}: {unknown.Count} documented ID(s) in the XML doc file have no reflection-side counterpart (the doc-id builder cannot reproduce them, so their doc lines would silently vanish): {sample}");
        }
    }

    /// <summary>Text content of a summary element with inline tags collapsed: cref/name references keep their last path segment.</summary>
    private static string Flatten(XElement element)
    {
        StringBuilder builder = new StringBuilder();
        foreach (XNode node in element.Nodes())
        {
            switch (node)
            {
                case XText text:
                    builder.Append(text.Value);
                    break;
                case XElement inline:
                {
                    string? reference = inline.Attribute("cref")?.Value ?? inline.Attribute("name")?.Value;
                    if (!string.IsNullOrEmpty(inline.Value))
                    {
                        builder.Append(Flatten(inline));
                    }
                    else if (reference != null)
                    {
                        // cref values carry a "T:"-style prefix, a dotted path and, for a method, a parameter list whose types are dotted too; the path's last segment, less its generic arity (`1, ``1), is the readable name.
                        string trimmed = reference.Length > 2 && reference[1] == ':' ? reference.Substring(2) : reference;
                        int parameters = trimmed.IndexOf('(');
                        string path = parameters >= 0 ? trimmed.Substring(0, parameters) : trimmed;
                        string name = path.Split('.').Last();
                        int arity = name.IndexOf('`');
                        builder.Append(arity >= 0 ? name.Substring(0, arity) : name);
                    }
                    break;
                }
                default:
                    break;
            }
        }
        return builder.ToString();
    }
}
