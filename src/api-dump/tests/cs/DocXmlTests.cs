using System.Xml.Linq;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

public class DocXmlTests
{
    private static DocXml ParseMember(string member)
    {
        return DocXml.Parse(XDocument.Parse($"<doc><members>{member}</members></doc>"), "fixture.xml");
    }

    [Test]
    public void BareText_Throws()
    {
        Assert.That(() => ParseMember("<member name=\"T:Fixture.Bare\">Bare text with no summary.</member>"), Throws.TypeOf<ApiDumpException>().With.Message.Contains("T:Fixture.Bare"));
    }

    [Test]
    public void EmptySummary_Throws()
    {
        Assert.That(() => ParseMember("<member name=\"T:Fixture.Empty\"><summary>  </summary></member>"), Throws.TypeOf<ApiDumpException>().With.Message.Contains("T:Fixture.Empty"));
    }

    [Test]
    public void TagsWithoutASummary_PassWithNoDocLine()
    {
        DocXml docs = ParseMember("<member name=\"M:Fixture.Inherits\"><inheritdoc/></member><member name=\"M:Fixture.Params(System.Int32)\"><param name=\"x\">The x.</param></member>");
        Assert.That(docs.SummaryFor("M:Fixture.Inherits"), Is.Null);
        Assert.That(docs.SummaryFor("M:Fixture.Params(System.Int32)"), Is.Null);
    }

    [Test]
    public void Crefs_RenderTheirMembersLastName()
    {
        DocXml docs = ParseMember("<member name=\"T:Fixture.Refs\"><summary>See <see cref=\"T:Fixture.Other\"/>, <see cref=\"M:Fixture.Other.Convert(Fixture.Thing,System.Int32)\"/> and <see cref=\"M:Fixture.Other.Make\"/>, as <see cref=\"M:Fixture.Other.Register``1(Fixture.Handler{``0})\"/> in <see cref=\"T:Fixture.Box`1\"/>.</summary></member>");
        Assert.That(docs.SummaryFor("T:Fixture.Refs"), Is.EqualTo("See Other, Convert and Make, as Register in Box."));
    }

    [Test]
    public void Summary_YieldsItsFirstLine()
    {
        Assert.That(ParseMember("<member name=\"T:Fixture.Good\"><summary>\n  First line.\n  Second line.\n</summary></member>").SummaryFor("T:Fixture.Good"), Is.EqualTo("First line."));
    }
}
