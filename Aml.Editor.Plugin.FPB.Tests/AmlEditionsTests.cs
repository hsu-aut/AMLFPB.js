// Tests for src/AmlEditions.cs (xUnit). Copy into your test project and change
// only the two lines marked "<- change". Every test must pass unchanged.

using System.Xml.Linq;
using Aml.Engine.CAEX;
using Aml.Editor.Plugin.FPB.Editions;
using Xunit;

namespace Aml.Editor.Plugin.FPB.Tests;

public class AmlEditionsTests
{
    /// <summary>A CAEX 3.0 document whose SuperiorStandardVersion elements are exactly <paramref name="standards"/>.</summary>
    private static CAEXDocument Caex3(params string[] standards)
    {
        var doc = CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX3_0);
        var file = doc.CAEXFile.Node;
        foreach (var old in file.Elements().Where(e => e.Name.LocalName == "SuperiorStandardVersion").ToList()) old.Remove();
        foreach (var s in standards.Reverse())
            file.AddFirst(new XElement(file.Name.Namespace + "SuperiorStandardVersion", s));
        return doc;
    }

    [Theory]
    [InlineData("AutomationML 2.10")]   // the AutomationML Editor's spelling
    [InlineData("AutomationML 2.1")]    // Aml.Engine's for a new document
    [InlineData("AutomationML 2.11")]
    [InlineData(" AutomationML 2.10 ")]
    [InlineData("automationml 2.10")]
    public void CAEX_3_0_with_AutomationML_2_is_Edition_2(string standard)
    {
        var edition = AmlEditions.Of(Caex3(standard));

        Assert.Equal(AmlEdition.Edition2, edition.Edition);
        Assert.True(edition.Supported);
        Assert.Equal(new[] { standard.Trim() }, edition.StandardVersions);
    }

    [Fact]
    public void A_new_document_of_Aml_Engine_is_Edition_2()
    {
        var edition = AmlEditions.Of(CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX3_0));

        Assert.Equal(AmlEdition.Edition2, edition.Edition);
    }

    [Fact]
    public void CAEX_3_0_without_a_SuperiorStandardVersion_counts_as_Edition_2()
    {
        var edition = AmlEditions.Of(Caex3());

        Assert.Equal(AmlEdition.Edition2, edition.Edition);
        Assert.Empty(edition.StandardVersions);
    }

    [Theory]
    [InlineData("AutomationML 3.0")]
    [InlineData("AutomationML 3")]
    [InlineData("AutomationML 4.1")]
    public void Another_major_version_of_AutomationML_is_Other(string standard)
    {
        var edition = AmlEditions.Of(Caex3(standard));

        Assert.Equal(AmlEdition.Other, edition.Edition);
        Assert.False(edition.Supported);
        Assert.Equal(standard, edition.Standard);
    }

    [Fact]
    public void One_SuperiorStandardVersion_of_another_edition_is_enough_for_Other()
    {
        var edition = AmlEditions.Of(Caex3("AutomationML 2.10", "AutomationML 3.0"));

        Assert.Equal(AmlEdition.Other, edition.Edition);
        Assert.Equal("AutomationML 3.0", edition.Standard);
    }

    [Fact]
    public void A_standard_other_than_AutomationML_beside_it_does_not_count()
    {
        var edition = AmlEditions.Of(Caex3("AutomationML 2.10", "VDI/VDE 3682 2015"));

        Assert.Equal(AmlEdition.Edition2, edition.Edition);
    }

    [Fact]
    public void CAEX_2_15_is_Edition_1()
    {
        var edition = AmlEditions.Of(CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX2_15));

        Assert.Equal(AmlEdition.Edition1, edition.Edition);
        Assert.False(edition.Supported);
        Assert.Equal("2.15", edition.CaexVersion);
    }

    [Fact]
    public void Describe_names_the_edition()
    {
        Assert.Equal("AutomationML Edition 2 (AutomationML 2.10)", AmlEditions.Of(Caex3("AutomationML 2.10")).Describe());
        Assert.Equal("AutomationML 3.0 (CAEX 3.0)", AmlEditions.Of(Caex3("AutomationML 3.0")).Describe());
        Assert.Equal("AutomationML Edition 1 (CAEX 2.15)",
            AmlEditions.Of(CAEXDocument.New_CAEXDocument(CAEXDocument.CAEXSchema.CAEX2_15)).Describe());
    }

    [Fact]
    public void Require_lets_Edition_2_pass_and_refuses_another_with_a_message()
    {
        AmlEditions.Require(Caex3("AutomationML 2.10"), "MyPlugin");

        var ex = Assert.Throws<AmlEditionException>(() => AmlEditions.Require(Caex3("AutomationML 3.0"), "MyPlugin"));
        Assert.Contains("AutomationML 3.0", ex.Message);
        Assert.Contains("MyPlugin works with AutomationML Edition 2", ex.Message);
    }
}
