using Squirrel.Core;

namespace Squirrel.Tests;

public class KnowledgeModelTests
{
    [Fact]
    public void The_vocabularies_are_the_ones_of_D80_and_D91()
    {
        Assert.Equal(["proposed", "active", "archived"], KnowledgeModel.TopicStates);
        Assert.Equal(["topic", "project"], KnowledgeModel.TopicKinds);
        Assert.Equal(["person", "organisation", "project", "concept", "book", "skill"], KnowledgeModel.EntityTypes);
        Assert.Equal(["owner", "model", "tag"], KnowledgeModel.Origins);
        Assert.Equal(2, KnowledgeModel.MaxDepth);
        Assert.Equal(
            [("item-topic", "item", "topic"), ("item-entity", "item", "entity"), ("entity-topic", "entity", "topic"), ("related", "topic", "topic"), ("part-of", "topic", "topic"), ("same-as", "entity", "entity"), ("mentions", "item", "item"), ("created-by", "item", "entity")],
            KnowledgeModel.LinkKinds.Select(k => (k.Key, k.Value.From, k.Value.To)));
        Assert.Equal(("item", "topic", "entity"), (KnowledgeModel.Item, KnowledgeModel.Topic, KnowledgeModel.Entity));
    }

    [Fact]
    public void A_key_is_trimmed_and_lower_case()
    {
        Assert.Equal("martin fowler", KnowledgeModel.Key("  Martin FOWLER "));
    }

    [Fact]
    public void Require_accepts_a_listed_value_and_names_the_choices_in_the_error()
    {
        KnowledgeModel.Require(KnowledgeModel.TopicStates, "active", "state");

        var ex = Assert.Throws<ArgumentException>(() => KnowledgeModel.Require(KnowledgeModel.TopicStates, "deleted", "state"));
        Assert.Equal("state", ex.ParamName);
        Assert.StartsWith("state 'deleted' is not one of: proposed, active, archived.", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_name_is_refused(string name)
    {
        Assert.Equal("name", Assert.Throws<ArgumentException>(() => KnowledgeModel.RequireName(name)).ParamName);
    }

    [Fact]
    public void A_name_is_trimmed()
    {
        Assert.Equal("Acme", KnowledgeModel.RequireName(" Acme "));
    }
}
