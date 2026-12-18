using System.Text.Json;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ResourceIdentityTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Name_normalization_trims_lowercases_and_collapses_whitespace()
    {
        Assert.Equal("fabric api", ResourceIdentity.NormalizeName("  Fabric \t  API\n"));
        Assert.Equal("sodium", ResourceIdentity.NormalizeName("SODIUM"));
        Assert.Equal("", ResourceIdentity.NormalizeName("   "));
        Assert.Equal("", ResourceIdentity.NormalizeName(null));
    }

    [Theory]
    [InlineData("""{"slug":"  Fabric-API ","title":"  Fabric   API "}""", "slug:fabric-api", "name:fabric api")]
    [InlineData("""{"slug":"fabric-api","name":"Fabric API"}""", "slug:fabric-api", "name:fabric api")]
    [InlineData("""{"slug":"fab ric","title":"Fabric\n\tAPI"}""", "slug:fab ric", "name:fabric api")]
    public void Project_tokens_match_shared_resolver_identity_rules(string json, string slugToken, string nameToken)
    {
        var tokens = ResourceIdentity.FromProject(Json(json));
        Assert.Equal(new HashSet<string> { slugToken, nameToken }, tokens);
    }

    [Fact]
    public void Project_tokens_prefer_name_over_title_and_reject_blank_values()
    {
        Assert.Contains("name:name value", ResourceIdentity.FromProject(Json("""{"name":"Name Value","title":"Title Value"}""")));
        Assert.Contains("name:title value", ResourceIdentity.FromProject(Json("""{"name":"  ","title":"Title Value"}""")));
        Assert.Empty(ResourceIdentity.FromProject(Json("""{"slug":"   ","name":"   ","title":"  "}""")));
        Assert.Empty(ResourceIdentity.FromProject(Json("[]")));
    }

    [Fact]
    public void Overlap_requires_a_shared_normalized_token()
    {
        var cf = ResourceIdentity.FromProject(Json("""{"slug":"fabric-api","name":"Fabric API"}"""));
        var mr = ResourceIdentity.FromProject(Json("""{"slug":"fabric-api","title":"Fabric  API"}"""));
        var other = ResourceIdentity.FromProject(Json("""{"slug":"sodium","title":"Sodium"}"""));

        Assert.True(ResourceIdentity.Overlaps(cf, mr));
        Assert.False(ResourceIdentity.Overlaps(cf, other));
        Assert.False(ResourceIdentity.Overlaps(cf, new HashSet<string>()));
        Assert.False(ResourceIdentity.Overlaps(new HashSet<string>(), cf));
    }

    [Fact]
    public void Union_merges_tokens_without_leaking_between_sources()
    {
        var left = ResourceIdentity.FromProject(Json("""{"slug":"fabric-api","title":"Fabric API"}"""));
        var right = ResourceIdentity.FromProject(Json("""{"slug":"sodium","title":"Sodium"}"""));

        var union = ResourceIdentity.Union([left, right]);

        Assert.Equal(4, union.Count);
        Assert.Contains("slug:fabric-api", union);
        Assert.Contains("name:sodium", union);
    }
}
