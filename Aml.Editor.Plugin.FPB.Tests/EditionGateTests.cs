// The gate and the edition line of the plugin (aml-edition-check, RECIPE
// step 4 and 5): every document enters through AttachDocument; another edition
// leaves the plugin without a document.

using System.Windows;
using System.Xml.Linq;
using Aml.Engine.CAEX;
using Xunit;

namespace Aml.Editor.Plugin.FPB.Tests;

public class EditionGateTests
{
    private static FpbPlugin NewPlugin() => new FpbPlugin();

    private static void Open(FpbPlugin plugin, CAEXDocument doc) => plugin.DocumentLoaded(doc);

    // New Process is on only while a document is attached. The button's command
    // is asked directly: IsEnabled follows it only after the next requery.
    private static bool DocumentCommandOn(FpbPlugin plugin) =>
        ((System.Windows.Controls.Button)plugin.FindName("PlaceholderNewProcessButton")).Command.CanExecute(null);

    private static System.Windows.Controls.TextBlock EditionTextOf(FpbPlugin plugin) =>
        (System.Windows.Controls.TextBlock)plugin.FindName("EditionText");

    private static FrameworkElement EditionBandOf(FpbPlugin plugin) =>
        (FrameworkElement)plugin.FindName("EditionBand");

    private static CAEXDocument Caex3(string standard)
    {
        var doc = CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX3_0);
        var file = doc.CAEXFile.Node;
        foreach (var old in file.Elements().Where(e => e.Name.LocalName == "SuperiorStandardVersion").ToList()) old.Remove();
        file.AddFirst(new XElement(file.Name.Namespace + "SuperiorStandardVersion", standard));
        return doc;
    }

    /// <summary>Runs <paramref name="body"/> on an STA thread, as WPF controls need. Rethrows its failure.</summary>
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Exception("Failed on the STA thread", failure);
    }

    [Fact]
    public void An_Edition_2_document_is_named_and_worked_with()
    {
        string text = ""; bool band = false, on = false;
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, Caex3("AutomationML 2.10"));
            text = EditionTextOf(plugin).Text;
            band = EditionBandOf(plugin).Visibility == Visibility.Visible;
            on = DocumentCommandOn(plugin);
        });

        Assert.Equal("AutomationML Edition 2 (AutomationML 2.10)", text);
        Assert.True(band);
        Assert.True(on);
    }

    [Fact]
    public void A_document_of_another_edition_is_left_alone_and_the_plugin_says_why()
    {
        string text = ""; bool band = false, on = true;
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, Caex3("AutomationML 3.0"));
            text = EditionTextOf(plugin).Text;
            band = EditionBandOf(plugin).Visibility == Visibility.Visible;
            on = DocumentCommandOn(plugin);
        });

        Assert.True(band);
        Assert.Contains("AutomationML 3.0", text);
        Assert.Contains("Edition 2", text);
        Assert.False(on);
    }

    [Fact]
    public void An_Edition_2_document_after_one_of_another_edition_is_worked_with_again()
    {
        string text = ""; bool on = false;
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, Caex3("AutomationML 3.0"));
            Open(plugin, Caex3("AutomationML 2.1"));
            text = EditionTextOf(plugin).Text;
            on = DocumentCommandOn(plugin);
        });

        Assert.Equal("AutomationML Edition 2 (AutomationML 2.1)", text);
        Assert.True(on);
    }

    [Fact]
    public void An_Edition_1_document_is_named_as_such()
    {
        string text = "";
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX2_15));
            text = EditionTextOf(plugin).Text;
        });

        Assert.Equal("AutomationML Edition 1 (CAEX 2.15)", text);
    }

    [Fact]
    public void An_Edition_1_document_is_worked_with_as_before()
    {
        bool on = false;
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX2_15));
            on = DocumentCommandOn(plugin);
        });

        Assert.True(on);
    }

    [Fact]
    public void Without_a_document_no_edition_is_shown()
    {
        bool band = true;
        OnSta(() =>
        {
            var plugin = NewPlugin();
            Open(plugin, Caex3("AutomationML 2.10"));
            plugin.DocumentUnLoaded();
            band = EditionBandOf(plugin).Visibility == Visibility.Visible;
        });

        Assert.False(band);
    }
}
