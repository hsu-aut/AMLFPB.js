// Housekeeping of the open document asked for by R. Drath (2026-12-07): the
// ExternalReferences of the libraries point where they can be fetched, and the
// IDs older versions of the plugin wrote in braces lose them.

using Aml.Editor.Plugin.FPB.Localization;
using Aml.Engine.CAEX;
using FpbMapper.Conversion;

namespace Aml.Editor.Plugin.FPB.Views;

public static class DocumentHousekeeping
{
    /// <summary>IDs in braces in the FPD instance hierarchies that <see cref="RemoveBraces"/> can write without.</summary>
    public static int CountBracedIds(CAEXDocument doc) => CaexIds.CountRemovable(doc);

    /// <summary>Library references of the document whose Path differs from <paramref name="locations"/>.</summary>
    public static int CountOtherLocations(CAEXDocument doc, LibraryLocations locations) =>
        doc.CAEXFile.ExternalReference.Count(e => locations.PathFor(e.Alias) is { } path && e.Path != path);

    /// <summary>Points the library references to <paramref name="locations"/>; returns how many changed.</summary>
    public static int ApplyLibraries(CAEXDocument doc, LibraryLocations locations) => locations.ApplyTo(doc.CAEXFile);

    /// <summary>Writes the IDs of the FPD instance hierarchies without braces.</summary>
    public static BraceReport RemoveBraces(CAEXDocument doc) => CaexIds.RemoveBraces(doc);

    /// <summary>What the dialog says about <paramref name="count"/> references that point elsewhere.</summary>
    public static string OtherLocationsText(int count) =>
        count == 0 ? L.T("Its library references use these locations.")
        : count == 1 ? L.T("1 of its library references points elsewhere.")
        : L.T("{0} of its library references point elsewhere.", count);

    /// <summary>What the dialog says about <paramref name="count"/> IDs in braces.</summary>
    public static string BracedIdsText(int count) =>
        count == 0 ? L.T("No ID in its FPD InstanceHierarchies is written in braces.")
        : count == 1 ? L.T("1 ID in its FPD InstanceHierarchies is written in braces.")
        : L.T("{0} IDs in its FPD InstanceHierarchies are written in braces.", count);

    /// <summary>What the dialog says after the library references took the locations.</summary>
    public static string LocationsChangedText(int changed) =>
        changed == 1 ? L.T("1 library reference changed. Save the document in the editor to keep it.")
        : L.T("{0} library references changed. Save the document in the editor to keep them.", changed);

    /// <summary>What the dialog says after the IDs lost their braces.</summary>
    public static string IdsChangedText(int changed, int kept) =>
        kept == 0
            ? (changed == 1 ? L.T("1 ID written without braces. Save the document in the editor to keep it.")
                : L.T("{0} IDs written without braces. Save the document in the editor to keep them.", changed))
            : kept == 1
                ? L.T("{0} IDs written without braces, 1 kept because another object has the same ID without braces (see the log). Save the document in the editor to keep them.", changed)
                : L.T("{0} IDs written without braces, {1} kept because another object has the same ID without braces (see the log). Save the document in the editor to keep them.", changed, kept);
}
