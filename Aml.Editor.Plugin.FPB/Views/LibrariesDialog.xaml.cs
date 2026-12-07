using System.Windows;
using Aml.Editor.Plugin.FPB.Diagnostics;
using Aml.Editor.Plugin.FPB.Localization;
using Aml.Engine.CAEX;
using FpbMapper.Conversion;

namespace Aml.Editor.Plugin.FPB.Views;

/// <summary>
/// Where the libraries are (kept in the settings on OK) and two changes to the
/// open document: its library references take the locations, its IDs lose the
/// braces older versions wrote. Both change the document right away, like an
/// Update of a process view; the editor saves them with the file.
/// </summary>
public partial class LibrariesDialog : Window
{
    private readonly CAEXDocument? _document;
    private readonly Action _idsChanged;

    /// <summary>The locations when the dialog closed with OK, or the last ones the open document took.</summary>
    public LibraryLocations Locations { get; private set; }

    /// <summary>The open document took locations; they are kept even when the dialog is cancelled.</summary>
    public bool AppliedToDocument { get; private set; }

    /// <param name="document">The open document, or null when none can be changed.</param>
    /// <param name="idsChanged">Called after IDs changed, so the process views are built again.</param>
    public LibrariesDialog(LibraryLocations locations, CAEXDocument? document, Action idsChanged)
    {
        InitializeComponent();
        Locations = locations;
        _document = document;
        _idsChanged = idsChanged;
        Show(locations);
        UpdateState();
    }

    private LibraryLocations Entered() => new(
        AmlBaseBox.Text?.Trim() ?? "",
        ObjectReferencesBox.Text?.Trim() ?? "",
        DiagramInterchangeBox.Text?.Trim() ?? "");

    /// <summary>What a reference takes: an empty field stands for the default location.</summary>
    private LibraryLocations Effective()
    {
        var settings = new PluginSettings();
        settings.SetLibraries(Entered());
        return settings.Libraries;
    }

    private void Show(LibraryLocations locations)
    {
        AmlBaseBox.Text = locations.AmlBase;
        ObjectReferencesBox.Text = locations.ObjectReferences;
        DiagramInterchangeBox.Text = locations.DiagramInterchange;
    }

    private void UpdateState()
    {
        UpdateLocations();
        UpdateBraces();
    }

    /// <summary>Cheap enough for every keystroke in a location field.</summary>
    private void UpdateLocations()
    {
        if (_document == null)
        {
            LocationsState.Text = L.T("No document is open that the plugin may change.");
            ApplyLocationsButton.IsEnabled = false;
            return;
        }
        var other = DocumentHousekeeping.CountOtherLocations(_document, Effective());
        LocationsState.Text = other == 0
            ? L.T("Its library references use these locations.")
            : L.T("{0} of its library references point elsewhere.", other);
        ApplyLocationsButton.IsEnabled = other > 0;
    }

    /// <summary>Goes through every object of the FPD hierarchies, so only on opening and after the button.</summary>
    private void UpdateBraces()
    {
        if (_document == null)
        {
            BracesState.Text = "";
            RemoveBracesButton.IsEnabled = false;
            return;
        }
        var braced = DocumentHousekeeping.CountBracedIds(_document);
        BracesState.Text = braced == 0
            ? L.T("No ID in its FPD InstanceHierarchies is written in braces.")
            : L.T("{0} IDs in its FPD InstanceHierarchies are written in braces.", braced);
        RemoveBracesButton.IsEnabled = braced > 0;
    }

    private void Location_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (IsLoaded) UpdateLocations();
    }

    private void DefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        Show(LibraryLocations.Default);
        UpdateLocations();
    }

    private void ApplyLocationsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        try
        {
            Locations = Effective();
            var changed = DocumentHousekeeping.ApplyLibraries(_document, Locations);
            AppliedToDocument = true;
            PluginLog.Info($"Library references of the open document moved: {changed}.");
            ResultText.Text = L.T("{0} library references changed. Save the document in the editor to keep them.", changed);
        }
        catch (Exception ex)
        {
            PluginLog.Error("Moving the library references failed", ex);
            ResultText.Text = L.T("The library references could not be changed: {0}", ex.Message);
        }
        UpdateLocations();
    }

    private void RemoveBracesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_document == null) return;
        try
        {
            var report = DocumentHousekeeping.RemoveBraces(_document);
            foreach (var warning in report.Warnings) PluginLog.Warn(warning);
            PluginLog.Info($"IDs written without braces: {report.Changed}, kept: {report.Warnings.Count}.");
            ResultText.Text = report.Warnings.Count == 0
                ? L.T("{0} IDs written without braces. Save the document in the editor to keep them.", report.Changed)
                : L.T("{0} IDs written without braces, {1} kept because another object has the same ID without braces (see the log). Save the document in the editor to keep them.", report.Changed, report.Warnings.Count);
            if (report.Changed > 0) _idsChanged();
        }
        catch (Exception ex)
        {
            PluginLog.Error("Writing the IDs without braces failed", ex);
            ResultText.Text = L.T("The IDs could not be changed: {0}", ex.Message);
        }
        UpdateState();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Locations = Effective();
        DialogResult = true;
    }
}
