using Jellyfin.Plugin.KasuMeta.Configuration;

namespace Jellyfin.Plugin.KasuMeta.Tests.Configuration;

public class SourceRulesTests
{
    [Fact]
    public void A_fresh_install_uses_tmdb_with_anilist_filling_text_and_terms()
    {
        var rules = SourceRules.Effective(new PluginConfiguration());

        Assert.Equal(["tmdb", "anilist"], rules[MetadataCategories.Name]);
        Assert.Equal(["tmdb"], rules[MetadataCategories.Tagline]); // AniList has no taglines
        Assert.Equal(["tmdb", "anilist"], rules[MetadataCategories.Tags]);
        Assert.Equal(["tmdb"], rules[MetadataCategories.OfImage("Logo")]);
        Assert.Empty(rules[MetadataCategories.OfImage("Thumb")]);
        Assert.Equal(MetadataCategories.All, rules.Keys.ToList());
    }

    [Fact]
    public void Saved_rules_win_and_unknown_or_unsupported_entries_are_dropped()
    {
        var config = new PluginConfiguration
        {
            TvdbEnabled = false,
            ProviderRules =
            [
                new ProviderRule { Category = "Overview", Providers = ["TVDB", "tmdb", "tvdb", "imdb"] },
                new ProviderRule { Category = "image:Primary", Providers = ["anilist", "tmdb"] },
                new ProviderRule { Category = "tagline", Providers = [] },
                new ProviderRule { Category = "studio", Providers = ["tmdb"] },
            ],
        };

        var rules = SourceRules.Effective(config);

        Assert.Equal(["tvdb", "tmdb"], rules[MetadataCategories.Overview]);
        Assert.Equal(["tmdb"], rules[MetadataCategories.OfImage("Primary")]);
        Assert.Empty(rules[MetadataCategories.Tagline]);
        Assert.Equal(["tmdb", "anilist"], rules[MetadataCategories.Name]); // not saved: legacy settings
        Assert.False(rules.ContainsKey("studio"));
    }

    [Fact]
    public void Only_listed_providers_with_their_key_are_used()
    {
        var config = new PluginConfiguration
        {
            TmdbApiKey = string.Empty,
            TvdbApiKey = "key",
            ProviderRules = [new ProviderRule { Category = "name", Providers = ["tvdb", "tmdb"] }],
        };

        Assert.Equal(["tvdb", "anilist"], SourceRules.Usable(config));
        Assert.Equal(["tvdb"], SourceRules.Active(config)[MetadataCategories.Name]);
        Assert.Empty(SourceRules.Active(config)[MetadataCategories.OfImage("Primary")]); // TMDB has no key
    }

    [Fact]
    public void The_default_has_no_fingerprint_and_any_change_has_one()
    {
        var config = new PluginConfiguration { TmdbApiKey = "key" };
        Assert.Null(SourceRules.Fingerprint(config));

        config.ProviderRules = [new ProviderRule { Category = "overview", Providers = ["anilist", "tmdb"] }];
        Assert.StartsWith("name=tmdb>anilist;overview=anilist>tmdb;", SourceRules.Fingerprint(config), StringComparison.Ordinal);

        // A key-less provider doesn't count, so setting its key is a change.
        config.ProviderRules = [new ProviderRule { Category = "overview", Providers = ["tvdb", "tmdb", "anilist"] }];
        Assert.Null(SourceRules.Fingerprint(config));
        config.TvdbApiKey = "key";
        Assert.NotNull(SourceRules.Fingerprint(config));
    }

    [Fact]
    public void Custom_providers_are_offered_for_what_they_map_after_the_built_in_ones()
    {
        var config = new PluginConfiguration { CustomProviders = [Support.SampleProviders.PerLocale(), Support.SampleProviders.Single()] };

        Assert.Equal(["tmdb", "tvdb", "anilist", "myapi", "tmdbx"], MetadataCategories.Supported(config, MetadataCategories.Name));
        Assert.Equal(["tmdb", "tvdb", "tmdbx"], MetadataCategories.Supported(config, MetadataCategories.Tagline));
        Assert.Equal(["tmdb", "tvdb", "myapi"], MetadataCategories.Supported(config, MetadataCategories.OfImage("Primary")));
        Assert.Empty(MetadataCategories.Supported(config, MetadataCategories.OfImage("Thumb")));
    }

    [Fact]
    public void A_listed_custom_provider_is_used_only_when_valid_on_and_keyed()
    {
        var provider = Support.SampleProviders.PerLocale();
        var config = new PluginConfiguration
        {
            CustomProviders = [provider],
            ProviderRules = [new ProviderRule { Category = "name", Providers = ["myapi", "tmdb"] }],
        };
        Assert.Equal(["myapi", "tmdb"], SourceRules.Effective(config)[MetadataCategories.Name]);
        Assert.Equal(["myapi", "anilist"], SourceRules.Usable(config)); // TMDB has no key

        provider.ApiKey = string.Empty;
        Assert.Equal(["myapi", "tmdb"], SourceRules.Effective(config)[MetadataCategories.Name]); // kept in the rules
        Assert.DoesNotContain("myapi", SourceRules.Usable(config));

        provider.ApiKey = "k";
        provider.NamePath = "data..title"; // invalid: dropped from the rules altogether
        Assert.Equal(["tmdb"], SourceRules.Effective(config)[MetadataCategories.Name]);
    }

    [Fact]
    public void Defining_a_provider_no_category_lists_keeps_the_default_fingerprint()
    {
        var config = new PluginConfiguration { TmdbApiKey = "key", CustomProviders = [Support.SampleProviders.PerLocale()] };
        Assert.Null(SourceRules.Fingerprint(config));

        config.ProviderRules = [new ProviderRule { Category = "name", Providers = ["tmdb", "myapi", "anilist"] }];
        var fingerprint = SourceRules.Fingerprint(config);
        Assert.Contains(";custom:myapi=" + CustomProviderRules.Hash(config.CustomProviders[0]), fingerprint, StringComparison.Ordinal);

        config.CustomProviders[0].NamePath = "data.name";
        Assert.NotEqual(fingerprint, SourceRules.Fingerprint(config));
    }
}
