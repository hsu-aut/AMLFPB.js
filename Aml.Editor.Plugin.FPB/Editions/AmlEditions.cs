// Which AutomationML edition a CAEX document is written for.
//
//   Edition 1  CAEX SchemaVersion 2.15
//   Edition 2  CAEX SchemaVersion 3.0, every SuperiorStandardVersion that names
//              AutomationML names major version 2 ("AutomationML 2.10" from the
//              AutomationML Editor, "AutomationML 2.1" from Aml.Engine, also
//              "AutomationML 2.11"), or there is none at all
//   Other      anything else, AutomationML Edition 3 among it
//
// Copy this file into your project and change only the namespace line.
// Source: aml-edition-check (MIT License, Copyright (c) 2026 Hamied Nabizada
// and contributors); first used in AMLOpcUa 0.5.2.

using System.Text.RegularExpressions;
using Aml.Engine.CAEX;

namespace Aml.Editor.Plugin.FPB.Editions;

public enum AmlEdition
{
    Edition1,
    Edition2,
    Other,
}

/// <param name="CaexVersion">The CAEX SchemaVersion of the file, such as "3.0".</param>
/// <param name="StandardVersions">Its SuperiorStandardVersion texts, trimmed, in document order.</param>
public sealed record AmlEditionInfo(AmlEdition Edition, string CaexVersion, IReadOnlyList<string> StandardVersions)
{
    /// <summary>True for AutomationML Edition 2, the only edition the plugin works with.</summary>
    public bool Supported => Edition == AmlEdition.Edition2;

    /// <summary>The SuperiorStandardVersion that names the edition: the first of another major version, else the first; null when there is none.</summary>
    public string? Standard =>
        StandardVersions.FirstOrDefault(s => AmlEditions.MajorOf(s) is { } m && m != 2) ?? StandardVersions.FirstOrDefault();

    /// <summary>Short English name for logs and messages, e.g. "AutomationML Edition 2 (AutomationML 2.10)".</summary>
    public string Describe() => Edition switch
    {
        AmlEdition.Edition1 => $"AutomationML Edition 1 (CAEX {CaexVersion})",
        AmlEdition.Edition2 => "AutomationML Edition 2" + (Standard != null ? $" ({Standard})" : $" (CAEX {CaexVersion})"),
        _ => Standard != null ? $"{Standard} (CAEX {CaexVersion})" : $"CAEX {CaexVersion}",
    };
}

/// <summary>Thrown by <see cref="AmlEditions.Require"/> for a document the tool does not work with.</summary>
public sealed class AmlEditionException(string message) : Exception(message);

public static class AmlEditions
{
    private static readonly Regex AutomationML =
        new(@"^AutomationML\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The edition <paramref name="document"/> is written for. Never throws for a loaded document.</summary>
    public static AmlEditionInfo Of(CAEXDocument document)
    {
        var file = document.CAEXFile;
        var caex = file.SchemaVersion ?? "";
        // Read from the XML: Aml.Engine models SuperiorStandardVersion differently in CAEX 2.15 and 3.0.
        var standards = file.Node.Elements()
            .Where(e => e.Name.LocalName == "SuperiorStandardVersion")
            .Select(e => e.Value.Trim())
            .Where(s => s.Length > 0)
            .ToList();
        var edition = caex switch
        {
            "2.15" => AmlEdition.Edition1,
            "3.0" when standards.All(s => MajorOf(s) is null or 2) => AmlEdition.Edition2,
            _ => AmlEdition.Other,
        };
        return new AmlEditionInfo(edition, caex, standards);
    }

    /// <summary>The major version an "AutomationML x.y" text names; null for a standard other than AutomationML.</summary>
    public static int? MajorOf(string standard)
    {
        var m = AutomationML.Match(standard.Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out var major) ? major : null;
    }

    /// <summary>Throws unless <paramref name="document"/> is AutomationML Edition 2.</summary>
    /// <param name="tool">The name the message gives the plugin or tool, such as "AMLPetriNet".</param>
    /// <exception cref="AmlEditionException">The document is of Edition 1 or of another edition.</exception>
    public static void Require(CAEXDocument document, string tool)
    {
        var edition = Of(document);
        if (edition.Supported) return;
        throw new AmlEditionException(
            $"The document is written for {edition.Describe()}. {tool} works with AutomationML Edition 2 " +
            "(CAEX 3.0, AutomationML 2.10) only; it neither reads nor changes documents of another edition.");
    }
}
