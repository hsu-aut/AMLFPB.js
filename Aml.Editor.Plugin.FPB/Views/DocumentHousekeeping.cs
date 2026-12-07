// Housekeeping of the open document asked for by R. Drath (2026-12-07): the
// ExternalReferences of the libraries point where they can be fetched, and the
// IDs older versions of the plugin wrote in braces lose them.

using Aml.Engine.CAEX;
using FpbMapper.Conversion;

namespace Aml.Editor.Plugin.FPB.Views;

public static class DocumentHousekeeping
{
    /// <summary>IDs in braces in the FPD instance hierarchies.</summary>
    public static int CountBracedIds(CAEXDocument doc) =>
        CaexToFpbJson.FindFpdInstanceHierarchies(doc)
            .SelectMany(CaexIds.ObjectsOf)
            .Count(o => o.ID is { Length: > 2 } id && id[0] == '{' && id[^1] == '}');

    /// <summary>Library references of the document whose Path differs from <paramref name="locations"/>.</summary>
    public static int CountOtherLocations(CAEXDocument doc, LibraryLocations locations) =>
        doc.CAEXFile.ExternalReference.Count(e => locations.PathFor(e.Alias) is { } path && e.Path != path);

    /// <summary>Points the library references to <paramref name="locations"/>; returns how many changed.</summary>
    public static int ApplyLibraries(CAEXDocument doc, LibraryLocations locations) => locations.ApplyTo(doc.CAEXFile);

    /// <summary>Writes the IDs of the FPD instance hierarchies without braces.</summary>
    public static BraceReport RemoveBraces(CAEXDocument doc) => CaexIds.RemoveBraces(doc);
}
