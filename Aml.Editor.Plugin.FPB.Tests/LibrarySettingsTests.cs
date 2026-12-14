// Where the plugin says the libraries are (Base Libraries, ObjectReferences,
// OMG diagram interchange) is a setting, so the plugin keeps working with later
// versions of the libraries (R. Drath, 2026-12-07). The open document can take
// the locations, and its IDs can lose the braces older versions wrote.

using Aml.Editor.Plugin.FPB.Diagnostics;
using Aml.Editor.Plugin.FPB.Views;
using Aml.Engine.CAEX;
using FpbMapper.Conversion;
using Xunit;

namespace Aml.Editor.Plugin.FPB.Tests;

public class LibrarySettingsTests
{
    private static readonly LibraryLocations Mine = new("libs/base.aml", "libs/refs.aml", "libs/dd.aml");

    private static CAEXDocument Document() =>
        FpbJsonToCaex.Convert(File.ReadAllText(Path.Combine("TestData", "Temperieren.json"))).Value;

    [Fact]
    public void Without_a_choice_the_libraries_are_where_the_mapper_says()
    {
        Assert.Equal(LibraryLocations.Default, new PluginSettings().Libraries);
    }

    [Fact]
    public void Chosen_locations_survive_saving_and_loading()
    {
        var settings = new PluginSettings();
        settings.SetLibraries(Mine);

        var back = PluginSettings.FromJson(settings.ToJson());

        Assert.Equal(Mine, back.Libraries);
    }

    [Fact]
    public void Choosing_the_defaults_keeps_nothing_so_later_defaults_apply()
    {
        var settings = new PluginSettings();
        settings.SetLibraries(Mine);
        settings.SetLibraries(LibraryLocations.Default);

        Assert.DoesNotContain("library", settings.ToJson());
    }

    [Fact]
    public void An_empty_field_means_the_default_location()
    {
        var settings = new PluginSettings();
        settings.SetLibraries(new LibraryLocations(" ", "libs/refs.aml", ""));

        Assert.Equal(LibraryLocations.Default.AmlBase, settings.Libraries.AmlBase);
        Assert.Equal("libs/refs.aml", settings.Libraries.ObjectReferences);
        Assert.Equal(LibraryLocations.Default.DiagramInterchange, settings.Libraries.DiagramInterchange);
    }

    [Fact]
    public void The_mapper_gets_the_chosen_locations()
    {
        var settings = new PluginSettings();
        settings.SetLibraries(Mine);

        var options = settings.MapperOptions(trace: null);

        Assert.Equal(Mine, options.Libraries);
        var doc = CAEXDocument.New_CAEXDocument();
        FpbJsonToCaex.CreateEmptyFpdInstanceHierarchy(doc, "IH", "P", options);
        Assert.Contains(doc.CAEXFile.ExternalReference, e => e.Path == "libs/base.aml");
    }

    [Fact]
    public void Counts_the_IDs_in_braces_of_the_FPD_hierarchies()
    {
        var doc = Document();
        Assert.Equal(0, DocumentHousekeeping.CountBracedIds(doc));

        var ih = doc.CAEXFile.InstanceHierarchy.First();
        ih.ID = "{" + ih.ID + "}";
        var element = ih.InternalElement.First();
        element.ID = "{" + element.ID + "}";
        Assert.Equal(2, DocumentHousekeeping.CountBracedIds(doc));
        // what the button cannot change is not counted
        ih.InternalElement.Append("NotAGuid").ID = "{not-a-guid}";
        Assert.Equal(2, DocumentHousekeeping.CountBracedIds(doc));

        DocumentHousekeeping.RemoveBraces(doc);
        Assert.Equal(0, DocumentHousekeeping.CountBracedIds(doc));
    }

    [Fact]
    public void The_counts_read_right_for_one_and_for_many()
    {
        var german = Aml.Editor.Plugin.FPB.Localization.L.German;
        try
        {
            Aml.Editor.Plugin.FPB.Localization.L.German = false;
            Assert.Equal("1 of its library references points elsewhere.", DocumentHousekeeping.OtherLocationsText(1));
            Assert.Equal("2 of its library references point elsewhere.", DocumentHousekeeping.OtherLocationsText(2));
            Assert.Equal("1 ID in its FPD InstanceHierarchies is written in braces.", DocumentHousekeeping.BracedIdsText(1));
            Assert.StartsWith("1 library reference changed.", DocumentHousekeeping.LocationsChangedText(1));
            Assert.StartsWith("1 ID written without braces.", DocumentHousekeeping.IdsChangedText(1, 0));

            Aml.Editor.Plugin.FPB.Localization.L.German = true;
            Assert.Equal("1 seiner Bibliotheksverweise zeigt woandershin.", DocumentHousekeeping.OtherLocationsText(1));
            Assert.Equal("3 seiner Bibliotheksverweise zeigen woandershin.", DocumentHousekeeping.OtherLocationsText(3));
            Assert.Equal("1 ID in seinen FPD-InstanceHierarchies steht in Klammern.", DocumentHousekeeping.BracedIdsText(1));
            Assert.Equal("96 IDs in seinen FPD-InstanceHierarchies stehen in Klammern.", DocumentHousekeeping.BracedIdsText(96));
            Assert.Equal("Keine ID in seinen FPD-InstanceHierarchies steht in Klammern.", DocumentHousekeeping.BracedIdsText(0));
            Assert.StartsWith("1 Bibliotheksverweis geändert.", DocumentHousekeeping.LocationsChangedText(1));
            Assert.StartsWith("1 ID ohne Klammern geschrieben.", DocumentHousekeeping.IdsChangedText(1, 0));
            Assert.StartsWith("5 IDs ohne Klammern geschrieben, 1 blieb,", DocumentHousekeeping.IdsChangedText(5, 1));
        }
        finally
        {
            Aml.Editor.Plugin.FPB.Localization.L.German = german;
        }
    }

    [Fact]
    public void Counts_the_references_that_point_elsewhere()
    {
        var doc = Document();
        Assert.Equal(0, DocumentHousekeeping.CountOtherLocations(doc, LibraryLocations.Default));
        Assert.Equal(3, DocumentHousekeeping.CountOtherLocations(doc, Mine));

        Assert.Equal(3, DocumentHousekeeping.ApplyLibraries(doc, Mine));
        Assert.Equal(0, DocumentHousekeeping.CountOtherLocations(doc, Mine));
    }
}
